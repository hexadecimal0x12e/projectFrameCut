using System.Security.Cryptography;
using System.Text;
using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Editing;

internal sealed class EditingSessionRegistry
{
    internal sealed class SessionRecord
    {
        public required Guid SessionId { get; init; }
        public Guid UserId { get; init; } = Guid.NewGuid();
        public required EditingSessionRole Role { get; init; }
        public required Guid ParentSessionId { get; init; }
        public string DisplayName { get; set; } = string.Empty;
        public string ClientId { get; set; } = string.Empty;
        public string PipeToken { get; set; } = string.Empty;
        public string TransportKind { get; set; } = string.Empty;
        public byte[]? TokenHash { get; init; }
        public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
        public DateTime? LastActivityUtc { get; set; }
        public bool IsDefault { get; init; }
        public bool Revoked { get; set; }
        public bool HasExplicitDisconnect { get; set; }
        public int ActiveConnections { get; set; }
        public DateTime? DisconnectedAtUtc { get; set; }
        public CancellationTokenSource? DisconnectGraceCts { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();

        public EditingSessionInfo ToInfo(IReadOnlyCollection<Guid>? heldClipIds = null, bool hasDirtyLocks = false, bool shadowEditEnabled = false) => new()
        {
            SessionId = SessionId,
            Role = Role,
            ClientId = ClientId,
            DisplayName = DisplayName,
            ParentSessionId = ParentSessionId,
            CreatedAtUtc = CreatedAtUtc,
            HeldClipIds = heldClipIds is null ? [] : [.. heldClipIds],
            PipeToken = PipeToken,
            Revoked = Revoked,
            Connected = IsDefault ? (!HasExplicitDisconnect || ActiveConnections > 0) : ActiveConnections > 0,
            DisconnectedAtUtc = DisconnectedAtUtc,
            TransportKind = TransportKind,
            ActiveConnectionCount = ActiveConnections,
            LastActivityUtc = LastActivityUtc,
            HasDirtyLocks = hasDirtyLocks,
            UserId = UserId,
            ShadowEditEnabled = shadowEditEnabled,
        };
    }

    private readonly object _gate = new();
    private readonly Dictionary<Guid, SessionRecord> _sessions = [];
    private readonly Dictionary<string, Guid> _pipeTokens = new(StringComparer.OrdinalIgnoreCase);

    public SessionRecord DefaultOwner { get; }

    public EditingSessionRegistry()
    {
        DefaultOwner = new SessionRecord
        {
            SessionId = Guid.NewGuid(),
            Role = EditingSessionRole.Owner,
            ParentSessionId = Guid.Empty,
            DisplayName = "owner",
            ClientId = string.Empty,
            TransportKind = "Direct",
            IsDefault = true,
        };
        _sessions[DefaultOwner.SessionId] = DefaultOwner;
    }

    public SessionRecord CreateSession(SessionRecord parent, EditingSessionRole role, string? displayName, string? token = null, bool bindPipeToken = false, string? transportKind = null, Guid userId = default)
    {
        if (!parent.Role.IsMasterOrOwner())
            throw new UnauthorizedAccessException("Only an Owner or Master session can derive new sessions.");
        if (!Enum.IsDefined(role))
            throw new ArgumentException($"Invalid session role '{role}'.");
        if (role == EditingSessionRole.Owner)
            throw new InvalidOperationException("Only one Owner session can exist per project.");

        token ??= Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = HashToken(token);
        var name = string.IsNullOrWhiteSpace(displayName) ? $"{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}"[..16] : displayName.Trim();
        var effectiveTransport = !string.IsNullOrWhiteSpace(transportKind) ? transportKind.Trim() : (bindPipeToken ? "NamedPipe" : "Direct");
        var effectiveUserId = userId != Guid.Empty ? userId : Guid.NewGuid();

        lock (_gate)
        {
            if (bindPipeToken && _pipeTokens.TryGetValue(token, out var existingId) && _sessions.TryGetValue(existingId, out var existing))
            {
                if (existing.Revoked) throw new UnauthorizedAccessException("The session pipe token has been revoked.");
                return existing;
            }

            var record = new SessionRecord
            {
                SessionId = Guid.NewGuid(),
                UserId = effectiveUserId,
                Role = role,
                ParentSessionId = parent.SessionId,
                DisplayName = name,
                ClientId = name,
                PipeToken = bindPipeToken ? token : string.Empty,
                TransportKind = effectiveTransport,
                TokenHash = hash,
                CreatedAtUtc = DateTime.UtcNow,
            };
            _sessions[record.SessionId] = record;
            if (bindPipeToken) _pipeTokens[token] = record.SessionId;
            return record;
        }
    }

    public SessionRecord BindPipeToken(SessionRecord requester, Guid targetSessionId, string token)
    {
        if (!requester.Role.IsMasterOrOwner())
            throw new UnauthorizedAccessException("Only an Owner or Master session can create additional pipes.");
        lock (_gate)
        {
            if (!_sessions.TryGetValue(targetSessionId, out var target) || target.Revoked)
                throw new KeyNotFoundException($"Editing session {targetSessionId} was not found or has been revoked.");
            if (requester.Role != EditingSessionRole.Owner && target.Role == EditingSessionRole.Owner)
                throw new UnauthorizedAccessException("Only the Owner session can bind an additional pipe to the Owner.");
            _pipeTokens[token] = target.SessionId;
            if (string.IsNullOrEmpty(target.PipeToken))
                target.PipeToken = token;
            if (string.IsNullOrEmpty(target.TransportKind) || string.Equals(target.TransportKind, "Direct", StringComparison.Ordinal))
                target.TransportKind = "NamedPipe";
            return target;
        }
    }

    public SessionRecord? TryGet(Guid sessionId)
    {
        lock (_gate)
            return _sessions.TryGetValue(sessionId, out var record) ? record : null;
    }

    public SessionRecord? TryGetByPipeToken(string token)
    {
        lock (_gate)
        {
            if (_pipeTokens.TryGetValue(token, out var id) && _sessions.TryGetValue(id, out var record))
                return record;
            return null;
        }
    }

    public (bool Accepted, Guid SessionId, int Role) AuthenticateBearerToken(string token, string? transportKind = null)
    {
        if (string.IsNullOrEmpty(token)) return (false, Guid.Empty, 0);
        var hash = HashToken(token);
        lock (_gate)
        {
            foreach (var record in _sessions.Values)
            {
                if (record.Revoked || record.TokenHash is null) continue;
                if (CryptographicOperations.FixedTimeEquals(record.TokenHash, hash))
                {
                    if (!string.IsNullOrWhiteSpace(transportKind) && !record.IsDefault
                        && (string.IsNullOrEmpty(record.TransportKind) || string.Equals(record.TransportKind, "Direct", StringComparison.Ordinal)))
                    {
                        record.TransportKind = transportKind;
                    }
                    return (true, record.SessionId, (int)record.Role);
                }
            }
            return (false, Guid.Empty, 0);
        }
    }

    public SessionRecord ResolveAuthenticated(RenderRequestEnvelope request)
    {
        if (request.AuthenticatedSessionId == Guid.Empty)
        {
            lock (_gate)
            {
                DefaultOwner.LastActivityUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(request.ClientId) && string.IsNullOrEmpty(DefaultOwner.ClientId))
                {
                    DefaultOwner.ClientId = request.ClientId;
                    if (string.Equals(DefaultOwner.DisplayName, "owner", StringComparison.Ordinal))
                        DefaultOwner.DisplayName = request.ClientId;
                }
            }
            return DefaultOwner;
        }
        var record = TryGet(request.AuthenticatedSessionId);
        if (record is null || record.Revoked)
            throw new UnauthorizedAccessException("The editing session is invalid or has been revoked.");
        lock (_gate)
        {
            record.LastActivityUtc = DateTime.UtcNow;
            if (!string.IsNullOrWhiteSpace(request.ClientId))
                record.ClientId = request.ClientId;
        }
        return record;
    }

    public SessionRecord ResolveEffectiveCaller(SessionRecord authenticated, Guid onBehalfOfSessionId)
    {
        if (onBehalfOfSessionId == Guid.Empty || onBehalfOfSessionId == authenticated.SessionId)
            return authenticated;
        if (!authenticated.Role.IsMasterOrOwner())
            throw new UnauthorizedAccessException("Only an Owner or Master session can act on behalf of another session.");
        var target = TryGet(onBehalfOfSessionId);
        if (target is null || target.Revoked)
            throw new UnauthorizedAccessException($"Target editing session {onBehalfOfSessionId} was not found or has been revoked.");
        if (authenticated.Role != EditingSessionRole.Owner && target.Role == EditingSessionRole.Owner)
            throw new UnauthorizedAccessException("Only the Owner session can act on behalf of the Owner.");
        return target;
    }

    public SessionRecord? MarkConnected(Guid sessionId, string clientId)
    {
        CancellationTokenSource? cancelGrace = null;
        SessionRecord? record;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out record)) return null;
            if (!string.IsNullOrWhiteSpace(clientId)) record.ClientId = clientId;
            record.ActiveConnections++;
            record.DisconnectedAtUtc = null;
            cancelGrace = record.DisconnectGraceCts;
            record.DisconnectGraceCts = null;
        }
        if (cancelGrace is not null)
        {
            try { cancelGrace.Cancel(); } catch (ObjectDisposedException) { }
        }
        return record;
    }

    public CancellationTokenSource? MarkDisconnected(Guid sessionId)
    {
        CancellationTokenSource? cancelPrevious = null;
        CancellationTokenSource? created = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out var record)) return null;
            if (record.ActiveConnections > 0) record.ActiveConnections--;
            if (record.IsDefault || record.Revoked || record.ActiveConnections > 0) return null;
            record.DisconnectedAtUtc = DateTime.UtcNow;
            cancelPrevious = record.DisconnectGraceCts;
            created = new CancellationTokenSource();
            record.DisconnectGraceCts = created;
        }
        if (cancelPrevious is not null)
        {
            try { cancelPrevious.Cancel(); } catch (ObjectDisposedException) { }
        }
        return created;
    }

    public void ClearGraceTimer(Guid sessionId, CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var record) && ReferenceEquals(record.DisconnectGraceCts, cts))
                record.DisconnectGraceCts = null;
        }
        cts.Dispose();
    }

    public SessionRecord Revoke(SessionRecord requester, Guid sessionId)
    {
        if (requester.Role != EditingSessionRole.Owner)
            throw new UnauthorizedAccessException("Only the Owner session can revoke editing sessions.");
        CancellationTokenSource? cancelGrace;
        CancellationTokenSource lifetime;
        SessionRecord record;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out record!))
                throw new KeyNotFoundException($"Editing session {sessionId} was not found.");
            if (record.IsDefault || record.Role == EditingSessionRole.Owner)
                throw new InvalidOperationException("The Owner session cannot be revoked.");
            record.Revoked = true;
            cancelGrace = record.DisconnectGraceCts;
            record.DisconnectGraceCts = null;
            lifetime = record.Lifetime;
            if (!string.IsNullOrEmpty(record.PipeToken))
                _pipeTokens.Remove(record.PipeToken);
        }
        if (cancelGrace is not null)
        {
            try { cancelGrace.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        return record;
    }

    public SessionRecord? RevokePipeToken(SessionRecord requester, string token)
    {
        CancellationTokenSource? cancelGrace = null;
        CancellationTokenSource? lifetime = null;
        SessionRecord? record;
        lock (_gate)
        {
            if (!_pipeTokens.TryGetValue(token, out var sessionId) || !_sessions.TryGetValue(sessionId, out record))
            {
                if (!requester.Role.IsMasterOrOwner())
                    throw new UnauthorizedAccessException("Only an Owner or Master session can revoke additional pipes.");
                return null;
            }
            if (requester.Role != EditingSessionRole.Owner
                && !(requester.Role == EditingSessionRole.Master && record.ParentSessionId == requester.SessionId))
                throw new UnauthorizedAccessException("Only the Owner or parent Master session can revoke this pipe.");
            if (record.IsDefault || record.Role == EditingSessionRole.Owner)
                throw new InvalidOperationException("The Owner session cannot be revoked.");
            record.Revoked = true;
            cancelGrace = record.DisconnectGraceCts;
            record.DisconnectGraceCts = null;
            lifetime = record.Lifetime;
            _pipeTokens.Remove(token);
        }
        if (cancelGrace is not null)
        {
            try { cancelGrace.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (lifetime is not null)
        {
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
        return record;
    }

    public List<EditingSessionInfo> List(Func<Guid, List<Guid>> heldClipsForSession, Func<Guid, bool>? hasDirtyLocksForSession = null,
        Func<Guid, bool>? isShadowEditEnabledForSession = null)
    {
        lock (_gate)
            return _sessions.Values
                .OrderBy(s => s.Role == EditingSessionRole.Owner ? 0 : s.Role == EditingSessionRole.Master ? 1 : 2)
                .ThenBy(s => s.CreatedAtUtc)
                .Select(s => s.ToInfo(
                    heldClipsForSession(s.SessionId),
                    hasDirtyLocksForSession?.Invoke(s.SessionId) ?? false,
                    isShadowEditEnabledForSession?.Invoke(s.SessionId) ?? false))
                .ToList();
    }

    public void CancelAllTimers()
    {
        List<CancellationTokenSource> timers = [];
        List<CancellationTokenSource> lifetimes = [];
        lock (_gate)
        {
            foreach (var s in _sessions.Values)
            {
                if (s.DisconnectGraceCts is { } cts)
                {
                    timers.Add(cts);
                    s.DisconnectGraceCts = null;
                }
                lifetimes.Add(s.Lifetime);
            }
        }
        foreach (var cts in timers)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        foreach (var lifetime in lifetimes)
        {
            try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
