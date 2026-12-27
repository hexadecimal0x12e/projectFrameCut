using projectFrameCut.Editing;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

using Path = System.IO.Path;
using Grid = Microsoft.Maui.Controls.Grid;
using Image = Microsoft.Maui.Controls.Image;
using Application = Microsoft.Maui.Controls.Application;

using projectFrameCut.Render;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Project;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Shared;
using projectFrameCut.DraftStuff;

using projectFrameCut.Setting.SettingManager;
using projectFrameCut.LivePreview;
using CommunityToolkit.Maui.Views;
using CommunityToolkit.Maui.Core;
using projectFrameCut.Services;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Asset;
using projectFrameCut.ViewModels;
using projectFrameCut.Render.Rendering;
using projectFrameCut.Render.Effect;
using System.Runtime;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;
using CommunityToolkit.Maui.Alerts;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Effect;
using ITransform = projectFrameCut.Render.RenderAPIBase.ClipAndTrack.ITransform;
using projectFrameCut.Render.RenderAPIBase.Plugins;
using System.Reflection;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Render.Contracts;
using System.Runtime.InteropServices;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.ApplicationAPIBase.Views.TabbedView;
using projectFrameCut.ApplicationAPIBase.Workspace;
using projectFrameCut.ApplicationAPIBase.Workspace.Modules;
using projectFrameCut.InteractableEditor;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Drawing.Base;
using projectFrameCut.ApplicationPluginBase.Effect;
using CommunityToolkit.Maui.Extensions;
using projectFrameCut.ApplicationAPIBase.Plugins;
using projectFrameCut.ApplicationAPIBase.Interaction;
using System.Security.Cryptography;
using System.Globalization;
using System.Text.Json.Nodes;

#if WINDOWS
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using System.Reflection.Metadata.Ecma335;

#endif

#if iDevices
using Foundation;
using UIKit;
using MobileCoreServices;
#if IOS
using projectFrameCut.Render.HwAccelEngine.Platforms.iOS;
#endif
#endif

#if ANDROID
using projectFrameCut.Render.HwAccelEngine.Platforms.Android;
using projectFrameCut.Render.HwAccelEngine;
using Microsoft.Maui.Platform;
#endif

namespace projectFrameCut;

public partial class DraftPage : ContentPage, IDraftPage
{
    #region handle changes
    private void TryMoveToInitialPreviewFrame(DraftStructureJSON draft)
    {
        if (_hasResolvedInitialPreviewFrame)
        {
            return;
        }

        _hasResolvedInitialPreviewFrame = true;

        if (_selected is not null || _selectedClipIds.Count > 0)
        {
            return;
        }

        if (_currentFrame > 0 || draft.Clips is null || draft.Clips.Length == 0)
        {
            return;
        }

        var firstVisualStartFrame = draft.Clips
            .Where(c => c.ShouldDisplayInUI && c.ClipType != ClipMode.AudioClip && c.ClipType != ClipMode.MarkingClip)
            .Select(c => (double)c.StartFrame)
            .DefaultIfEmpty(0)
            .Min();

        if (firstVisualStartFrame <= 0)
        {
            return;
        }

        _currentFrame = firstVisualStartFrame;
        SyncClipEditorCurrentFrame();
        UpdatePlayheadPosition();
        CurrentPlayheadLabel.Text = $"{TimeSpan.FromSeconds(_currentFrame * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";
    }

    private Task? RenderWorkerExit => IsRemoteProject ? _remoteProjectSession?.LocalRendererExit : RenderRpcBootstrap.WorkerExitTask;

    private IRenderClient? GetRenderWorkerClient()
        => IsRemoteProject ? _remoteProjectSession?.Client : RenderRpcBootstrap.TryGetClient(out var client) ? client : null;

    private async Task<bool> RestartRenderWorkerAsync(IRenderClient? client, CancellationToken ct)
    {
        if (_remoteProjectSession is not { } remote)
        {
            return await Task.Run(() => RenderRpcBootstrap.Restart(WorkingPath, ProjectName, client, ct), ct).ConfigureAwait(false);
        }
        if (!await remote.RestartLocalRendererAsync(client, ProjectName, ct).ConfigureAwait(false)) return false;
        previewer.RpcClient = remote.Client;
        return true;
    }

    private bool IsRenderBackendRecovering => UsesLocalRenderBackend &&
        (Volatile.Read(ref _renderBackendRecoveryPending) != 0 || RenderWorkerExit?.IsCompletedSuccessfully == true);

    private bool IsRenderBackendConnectionFailure(Exception ex) => UsesLocalRenderBackend &&
        (ex is RenderPipeException || ((ex is IOException or ObjectDisposedException) && IsRenderBackendRecovering));

    private void StartRenderBackendWatchdog()
    {
        if (!UsesLocalRenderBackend || _renderBackendWatchdogCts is not null) return;

        var cts = new CancellationTokenSource();
        _renderBackendWatchdogCts = cts;
        _renderBackendDisconnectedSinceUtc = DateTime.UtcNow;
        var token = cts.Token;
        _ = Task.Run(() => MonitorRenderBackendAsync(token));
        _ = Task.Run(() => MonitorRenderBackendExitAsync(token));
        if (IsRemoteProject && !(IsSplitRendering && _remoteProjectSession?.IsLocalDaemon == true)) return;
        if (!IsRemoteProject && EditingRpcBootstrap.ForProject(WorkingPath)?.WorkerExitTask is { } editingExit)
            _ = Task.Run(() => MonitorEditingWorkerExitAsync(editingExit, token));
        _ = Task.Run(() => MonitorExternalRpcRequestsAsync(token));
        _ = Task.Run(() => MonitorGuiRpcAsync(token));
        if (AllowUnauthorizedRpcStaticIdPipe)
            _ = Task.Run(() => OpenUnauthorizedStaticIdRpcPipeAsync(token));
    }

    private async Task MonitorEditingWorkerExitAsync(Task exited, CancellationToken ct)
    {
        try
        {
            await exited.WaitAsync(ct).ConfigureAwait(false);
            await Dispatcher.DispatchAsync(() =>
            {
                if (!AlreadyDisappeared && !ct.IsCancellationRequested)
                    SetStateFail(Localized.DraftPage_CannotSave_Exception(new IOException("The editing RPC worker has exited.")));
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Log(ex, "Monitor editing RPC worker", this); }
    }

    private void StopRenderBackendWatchdog()
    {
        var cts = Interlocked.Exchange(ref _renderBackendWatchdogCts, null);
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private async Task MonitorRenderBackendAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(RenderBackendHealthCheckIntervalMs, cancellationToken).ConfigureAwait(false);
                if (AlreadyDisappeared || _renderBackendRestartLock.CurrentCount == 0) continue;

#if ANDROID
                if (Volatile.Read(ref _renderBackendRetryAfter) == long.MaxValue)
                {
                    if (!Platforms.Android.AndroidPluginWorkerHost.IsConnected) continue;
                    Volatile.Write(ref _renderBackendRetryAfter, 0);
                }
#endif

                var client = GetRenderWorkerClient();
                if (Volatile.Read(ref _renderBackendRecoveryPending) != 0)
                {
                    if (Environment.TickCount64 < Volatile.Read(ref _renderBackendRetryAfter)) continue;
                    await RestartRenderBackendAsync(showErrorDialog: false, expectedClient: client,
                        checkCurrentClient: true, cancellationToken: cancellationToken).ConfigureAwait(false);
                    continue;
                }

                bool connected = false;
                if (client is not null)
                {
                    using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    probeCts.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        await RenderServerProcessManager.ProbeAsync(client, probeCts.Token).ConfigureAwait(false);
                        connected = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        Log(ex, "Probe render RPC backend connection", this);
                    }
                }

                if (connected)
                {
                    _renderBackendDisconnectedSinceUtc = null;
                    continue;
                }

                var now = DateTime.UtcNow;
                _renderBackendDisconnectedSinceUtc ??= now;
                if (now - _renderBackendDisconnectedSinceUtc < RenderBackendReconnectTimeout) continue;

                _renderBackendDisconnectedSinceUtc = now;
                await RestartRenderBackendAsync(showErrorDialog: false, captureThreadStacks: true, expectedClient: client,
                    checkCurrentClient: true, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log(ex, "Monitor render RPC backend", this);
            }
        }
    }

    private async Task MonitorRenderBackendExitAsync(CancellationToken cancellationToken)
    {
        var nextRestart = DateTime.MinValue;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var exitedWorker = RenderWorkerExit;
                if (exitedWorker is null)
                {
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                await exitedWorker.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (AlreadyDisappeared) return;
                if (!ReferenceEquals(exitedWorker, RenderWorkerExit)) continue;
                var retryAfter = Volatile.Read(ref _renderBackendRetryAfter);
                if (retryAfter == long.MaxValue)
                {
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var delay = Math.Max((long)(nextRestart - DateTime.UtcNow).TotalMilliseconds,
                    retryAfter - Environment.TickCount64);
                if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken).ConfigureAwait(false);
                await RestartRenderBackendAsync(showErrorDialog: false, exitedWorker: exitedWorker,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                nextRestart = DateTime.UtcNow.AddSeconds(5);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Log(ex, "Monitor render RPC backend process", this);
                try { await Task.Delay(5000, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            }
        }
    }

    private async Task RestartRenderBackendAsync(bool showErrorDialog, bool captureThreadStacks = false,
        Task? exitedWorker = null, IRenderClient? expectedClient = null, bool checkCurrentClient = false,
        CancellationToken cancellationToken = default)
    {
        if (!UsesLocalRenderBackend)
        {
            if (showErrorDialog)
                await DisplayAlertAsync(Localized._Info, Localized.DraftPage_RestartBackend_RemoteUnavailable, Localized._OK);
            return;
        }

        if (!cancellationToken.CanBeCanceled)
        {
            try { cancellationToken = _renderBackendWatchdogCts?.Token ?? cancellationToken; }
            catch (ObjectDisposedException) { return; }
        }
        try { await _renderBackendRestartLock.WaitAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        try
        {
            if (AlreadyDisappeared || cancellationToken.IsCancellationRequested) return;
            var currentClient = GetRenderWorkerClient();
            if (checkCurrentClient && !ReferenceEquals(currentClient, expectedClient)) return;
            if (exitedWorker is not null && !ReferenceEquals(exitedWorker, RenderWorkerExit)) return;
            Volatile.Write(ref _renderBackendRecoveryPending, 1);
            if (exitedWorker is not null) Log("Render RPC backend exited unexpectedly; restarting.", "warning");
#if WINDOWS && DEBUG
            if (captureThreadStacks && !IsRemoteProject)
                await Task.Run(RenderRpcBootstrap.CaptureThreadStacksBeforeRestart).ConfigureAwait(false);
#endif
            await Dispatcher.DispatchAsync(() =>
            {
                if (AlreadyDisappeared || cancellationToken.IsCancellationRequested) return;
                SetStateBusy();
                SetStatusText(Localized.DraftPage_RestartBackend_Restarting);
                CancelDynamicPreview();
                DynamicPreviewProvider.CancelClipWarmups();
            });
            cancellationToken.ThrowIfCancellationRequested();

            var pause = isPlaying || previewer.HasDynamicPreview ? PauseLivePreview(refreshPreview: false) : Task.CompletedTask;
            var restart = RestartRenderWorkerAsync(currentClient, cancellationToken);
            await Task.WhenAll(pause, restart).ConfigureAwait(false);
            if (!await restart.ConfigureAwait(false))
            {
                Volatile.Write(ref _renderBackendRecoveryPending, 0);
                Volatile.Write(ref _renderBackendRetryAfter, 0);
                Interlocked.Exchange(ref _renderBackendRecoveryFailures, 0);
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (AlreadyDisappeared) return;
            await previewer.RestoreBackendAsync(() => MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (AlreadyDisappeared) throw new OperationCanceledException();
                return DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: false);
            }), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (!AlreadyDisappeared)
            {
                await Dispatcher.DispatchAsync(async () =>
                {
                    if (AlreadyDisappeared || cancellationToken.IsCancellationRequested) return;
                    DynamicPreviewProvider.SetClips(previewer.Clips);
                    var refresh = RefreshPreviewFromCurrentProviderAsync(cancellationToken);
                    try { await refresh.WaitAsync(cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        _ = refresh.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        throw;
                    }
                    if (AlreadyDisappeared || cancellationToken.IsCancellationRequested) return;
                    SetStateOK();
                    SetStatusText(Localized.DraftPage_RestartBackend_Succeeded);
                });
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (AlreadyDisappeared) return;
            _renderBackendDisconnectedSinceUtc = null;
            Interlocked.Exchange(ref _renderBackendRecoveryFailures, 0);
            Volatile.Write(ref _renderBackendRetryAfter, 0);
            Volatile.Write(ref _renderBackendRecoveryPending, 0);
            Log("Render RPC backend restarted and project session restored.");
        }
#if ANDROID
        catch (Platforms.Android.AndroidWorkerLaunchCanceledException)
        {
            Volatile.Write(ref _renderBackendRetryAfter, long.MaxValue);
        }
#endif
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || AlreadyDisappeared) { }
        catch (Exception ex)
        {
            _renderBackendDisconnectedSinceUtc = DateTime.UtcNow;
            var failures = Math.Min(Interlocked.Increment(ref _renderBackendRecoveryFailures), 4);
            Volatile.Write(ref _renderBackendRetryAfter, Environment.TickCount64 + Math.Min(30000, 5000L << (failures - 1)));
            Log(ex, "Restart render RPC backend", this);
            if (!AlreadyDisappeared)
            {
                await Dispatcher.DispatchAsync(() =>
                {
                    SetStateFail($"{Localized.DraftPage_RestartBackend_Failed} {Localized._ExceptionTemplate(ex)}");
                });
                if (showErrorDialog)
                    await DisplayAlertAsync(Localized._Error, $"{Localized.DraftPage_RestartBackend_Failed} {Localized._ExceptionTemplate(ex)}", Localized._OK);
            }
        }
        finally
        {
            _renderBackendRestartLock.Release();
        }
    }

    private async void DraftChanged(object? sender, ClipUpdateEventArgs e)
    {
        // RPC requests await their own draft update after applying all changes.
        if (!IsGuiRpcRequest) await DraftChangedAsync(sender, e);
    }

    private async Task DraftChangedAsync(object? sender, ClipUpdateEventArgs e, bool throwOnFailure = false,
        CancellationToken cancellationToken = default, DraftStructureJSON? committedDraft = null, bool effectGraphChanged = false)
    {
        throwOnFailure |= IsGuiRpcRequest || e.Operator == ClipChangeOperatorKind.ExternalRPC;
        cancellationToken.ThrowIfCancellationRequested();
        if (IsGuiBatchOverlayVisible && e.DetailInfo != "RPC batch") return;
        if (AlreadyDisappeared) return;
        if (e.DetailInfo == "__EFFECT_BINDING_CHANGED__")
        {
            if (!IsReadonly && !e.NoSave)
            {
                try
                {
                    var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, rebuildEffects: false);
                    if (ProjectEditing is { } editing && e.SourceId is Guid id && Clips.TryGetValue(id, out var clip))
                    {
                        await CommitProjectedGraphAsync(editing, draft, e, clip, cancellationToken);
                    }
                    else if (IsRemoteProject) ScheduleRemoteSave(e);
                    else await UpdatePreviewDraftAsync(draft, cancellationToken, e, refreshRender: false);
                }
                catch (Exception ex) when (!throwOnFailure) { Log(ex, "Update effect binding draft state", this); }
            }
            return;
        }
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var changeMark = new UserMarkRange("Draft.ApplyChanges", $"reason={e.Reason}, clip={e.SourceId}");
#endif
        using var busy = new PreviewBusyScope(this);
        CancelGeneratedSoundTrackSync();
        if (AlreadyDisappeared) return;
        if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview(refreshPreview: false);
        if (AlreadyDisappeared) return;
        CancelDynamicPreview();
        DynamicPreviewProvider.CancelClipWarmups();

        if (string.IsNullOrEmpty(WorkingPath))
        {
            SetStateFail(Localized.DraftPage_CannotSave_NoPath);
        }
        if (IsReadonly)
        {
            SetStateFail(Localized.DraftPage_CannotSave_Readonly);
        }

        UpdatePlayheadHeight();
        DraftStructureJSON d = null!;
        SetStateBusy();
        SetStatusText(Localized.DraftPage_ApplyingChanges);

        try
        {
            bool usePreparedRenderProject = Interlocked.Exchange(ref _renderProjectPrepared, 0) == 1 && committedDraft is null;
            await Dispatcher.DispatchAsync(() =>
            {
                if (AlreadyDisappeared) return;
                d = committedDraft ?? DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: ProjectEditing is not null || !IsRemoteProject);
            });
            if (AlreadyDisappeared) return;
            if (!usePreparedRenderProject && committedDraft is null && e.DetailInfo != "RPC batch")
            {
                if (!IsReadonly && !e.NoSave && effectGraphChanged && ProjectEditing is { } graphEditing
                    && e.SourceId is Guid graphId && Clips.TryGetValue(graphId, out var changedGraph))
                {
                    d = await CommitProjectedGraphAsync(graphEditing, d, e, changedGraph, cancellationToken);
                    await SyncPreviewFromEditingAsync(GetEditingVersion()!, d, cancellationToken);
                }
                else if (!IsReadonly && !e.NoSave && ProjectEditing is { } editing
                    && (e.SourceId ?? e.ChangedClipID) is Guid placementId
                    && (e.Reason is ClipUpdateReason.ClipItselfMove or ClipUpdateReason.ClipResized
                        || (e.Reason == ClipUpdateReason.PropertyChanged && e.DetailInfo == "timing"))
                    && TimelineEditing.ReadPlacement(d, placementId) is { } placement)
                {
                    d = await CommitProjectedEditAsync(editing, ProjectEditKind.PatchClip, d, e, placement, cancellationToken);
                    await SyncPreviewFromEditingAsync(GetEditingVersion()!, d, cancellationToken);
                }
                else if (!IsReadonly && !e.NoSave && ProjectEditing is { } vectorEditing && e.DetailInfo == Localized.VectorContentEditorView_Properties
                    && (e.SourceId ?? e.ChangedClipID) is Guid vectorId && d.Clips.FirstOrDefault(c => c.Id == vectorId) is { } vector
                    && vector.MetaData?.GetValueOrDefault(VectorClipEditing.ComponentsKey) is { } components)
                {
                    d = await CommitProjectedEditAsync(vectorEditing, ProjectEditKind.SetVectorDefinition, d, e,
                        new { ClipId = vectorId, Components = components.ToString(), UpdateBounds = false }, cancellationToken);
                    await SyncPreviewFromEditingAsync(GetEditingVersion()!, d, cancellationToken);
                }
                else await UpdatePreviewDraftAsync(d, cancellationToken, e);
            }
            else if (!usePreparedRenderProject && GetEditingVersion() is { } version)
                await SyncPreviewFromEditingAsync(version, d, cancellationToken);
            if (committedDraft is null && IsRemoteProject && !IsReadonly && !e.NoSave && !IsSessionSlave)
                ScheduleRemoteSave(e);
            cancellationToken.ThrowIfCancellationRequested();
            if (AlreadyDisappeared) return;
            ProjectDuration = Math.Max(GetEditingRenderDuration(d), d.AudioDuration);
            TryMoveToInitialPreviewFrame(d);
            {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
                using var editorMark = new UserMarkRange("Preview.UpdateEditors", $"clips={Clips.Count}");
#endif
                DynamicPreviewProvider.SetClips(previewer.Clips);
                await ClipEditor.UpdateClips(Clips, updateVisuals: false);
                SyncClipEditorCurrentFrame();
            }
            if (e.Reason == ClipUpdateReason.PropertyChanged)
                await RefreshPreviewAfterPropertyChangeAsync(throwOnFailure || e.Operator != ClipChangeOperatorKind.User, cancellationToken);
            else
                await RefreshPreviewFromCurrentProviderAsync(cancellationToken, throwOnFailure || e.Operator != ClipChangeOperatorKind.User);
            if (AlreadyDisappeared) return;
            if (e.Reason == ClipUpdateReason.PropertyChanged && e.SourceId is Guid clipId && ShouldWarmClipPreview(e.DetailInfo))
                StartClipPreviewWarmup(clipId);
            SetStatusText(Localized.DraftPage_ChangesApplied);
            SetStateOK();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex)
        {
            Log(ex, "Draft update cancelled during render RPC shutdown", this);
            if (throwOnFailure) throw;
        }
        catch (Exception ex)
        {
            Log(ex, "apply change", this);
            if (throwOnFailure) throw;
            if (AlreadyDisappeared || IsRenderBackendRecovering || IsRenderBackendConnectionFailure(ex)) return;
            SetStateFail(Localized._ExceptionTemplate(ex));
            if (e.Operator != ClipChangeOperatorKind.User) return;
#if DEBUG
            if (await DisplayAlertAsync(Localized._Error, Localized.DraftPage_ApplyChangesFail(ex), "Throw", Localized._OK)) throw;
#else
            await DisplayAlertAsync(Localized._Error, Localized.DraftPage_ApplyChangesFail(ex), Localized._OK);
#endif

        }

    }

    private async Task OnClipEditorUpdate()
    {
        using var busy = new PreviewBusyScope(this);
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var editorMark = new UserMarkRange("Draft.EditorUpdate");
#endif
        if (AlreadyDisappeared) return;

        if (isPlaying || previewer.HasDynamicPreview) await PauseLivePreview();
        if (AlreadyDisappeared) return;
        CancelDynamicPreview();
        DynamicPreviewProvider.CancelClipWarmups();
        var d = DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: ProjectEditing is not null || !IsRemoteProject);
        await UpdatePreviewDraftAsync(d, autoSave: !IsReadonly && !IsRemoteProject);
        DynamicPreviewProvider.SetClips(previewer.Clips);

        var currentX = PlayheadLine.TranslationX - TrackHeadLayout.Width + TimelineScrollView.ScrollX;
        if (currentX < 0) currentX = 0;
        var duration = PixelToFrame(currentX);
        _currentFrame = duration;
        SyncClipEditorCurrentFrame();

        if (UseDynamicPreview)
        {
            await RefreshDynamicPreviewOverlay();
        }
        else
        {
            await RenderOneFrame(duration);
        }

        if (IsRemoteProject && !IsReadonly && !IsSessionSlave) ScheduleRemoteSave(null);
    }

    private void ScheduleRemoteSave(ClipUpdateEventArgs? change)
    {
        _remoteSaveCancellation?.Cancel();
        var cts = _remoteSaveCancellation = new CancellationTokenSource();
        _ = SaveLaterAsync();

        async Task SaveLaterAsync()
        {
            try
            {
                await Task.Delay(change is null ? 3000 : 600, cts.Token);
                if (!AlreadyDisappeared) await Save(noSlot: change is null, args: change);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception ex) { Log(ex, "Save remote project", this); }
            finally
            {
                if (ReferenceEquals(_remoteSaveCancellation, cts)) _remoteSaveCancellation = null;
                cts.Dispose();
            }
        }
    }

    private EditingClient? ProjectEditing => IsRemoteProject
        ? _remoteProjectSession?.Editing
        : EditingRpcBootstrap.ForProject(WorkingPath)?.Client;

    internal EditingClient? EditingClient => ProjectEditing;
    internal projectFrameCut.Render.Contracts.IRenderClient? RenderClient => previewer.RpcClient;

    internal List<ProjectExternalSourceApproval> GetRenderExternalSourceApprovals()
    {
        if (!IsRemoteProject) return ProjectExternalSourceService.GetApprovals(WorkingPath);
        return _remoteProjectSession?.GetExternalSourceApprovals() ?? [];
    }

    internal void SetRemoteExternalSourceApprovals(IEnumerable<ProjectExternalSourceApproval> approvals)
    {
        _remoteProjectSession?.SetExternalSourceApprovals(approvals);
    }

    internal EditingRevision? GetEditingVersion()
    {
        lock (_editingVersionGate) return _editingVersion;
    }

    internal LocalEditingMutationScope BeginLocalEditingMutation()
    {
        Interlocked.Increment(ref _activeEditingMutations);
        return new LocalEditingMutationScope(this);
    }

    internal readonly struct LocalEditingMutationScope(DraftPage owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner._activeEditingMutations);
    }

    internal void ScheduleHistoryRefreshAfterEdit(EditingClient editing, EditingRevision applied, int delay = 600)
        => _ = RefreshHistoryAfterSaveAsync(editing, applied, delay);

    internal void InitializeEditingVersion(EditingRevision version, string? reason = null)
    {
        lock (_editingVersionGate)
        {
            if (_editingVersion is { } current && current.SessionId == version.SessionId
                && (current.Revision > version.Revision
                    || (current.ContentRevision > 0 && version.ContentRevision > 0 && current.ContentRevision > version.ContentRevision)))
                return;
            _editingVersion = version;
        }
        _initialEditingChangeReason = reason;
        CurrentSnapshotID = ProjectInfo.LastSnapshotID = version.SnapshotId;
    }

    private ApplyDraftStateRequest CaptureEditingDraft(DraftStructureJSON draft, ClipUpdateEventArgs? change, bool noSave,
        bool autoSave = false, bool previewOnly = false, Guid batchId = default) => new()
    {
        ProjectJson = JsonSerializer.Serialize(ProjectInfo, savingOpts),
        TimelineJson = JsonSerializer.Serialize(draft, savingOpts),
        UseServerAssets = true,
        ClipLengths = Clips.Values.Where(c => !c.isInfiniteLength && !c.IsGhost && !c.IsShadow)
            .Select(c => new EditingClipLength { Id = c.Id, Length = c.lengthInFrame, Maximum = c.maxFrameCount }).ToList(),
        NoSave = noSave, AutoSave = autoSave, PreviewOnly = previewOnly, MaximumSaveSlot = MaximumSaveSlot, BatchId = batchId,
        RenderDuration = GetEditingRenderDuration(draft),
        Change = change is null ? null : CaptureEditingChange(change),
        OnBehalfOfSessionId = ActingEditingSessionId
    };

    private static EditingChange CaptureEditingChange(ClipUpdateEventArgs change) => new()
    {
        ChangeReason = change.ToString(), Detail = change.DetailInfo ?? string.Empty, Operator = (int)change.Operator,
        OperatorName = change.OperatorDetailName ?? string.Empty, UserName = SettingsManager.GetSetting("UserName", "User"),
        UserId = SettingsManager.GetSettingAs("UserID", Guid.Empty, Guid.Empty)
    };

    private async Task<DraftStructureJSON> CommitProjectedEditAsync(EditingClient editing, ProjectEditKind kind, DraftStructureJSON draft,
        ClipUpdateEventArgs change, object parameters, CancellationToken ct)
    {
        ProjectEditResponse result;
        using (BeginLocalEditingMutation())
        {
            result = await editing.ExecuteProjectEditAsync(new()
            {
                Kind = kind, Tracks = Tracks.Keys.ToList(), SessionId = GetEditingVersion()?.SessionId ?? Guid.Empty,
                Basis = IsSessionSlave ? null : CaptureEditingDraft(draft, change, noSave: false),
                Change = CaptureEditingChange(change),
                ParametersJson = JsonSerializer.Serialize(parameters, savingOpts),
                OnBehalfOfSessionId = ActingEditingSessionId
            }, ct);
            InitializeEditingVersion(result.State.Version);
        }
        ScheduleHistoryRefreshAfterEdit(editing, result.State.Version);
        return JsonSerializer.Deserialize<DraftStructureJSON>(result.State.TimelineJson, savingOpts)!;
    }

    private Task<DraftStructureJSON> CommitProjectedGraphAsync(EditingClient editing, DraftStructureJSON draft,
        ClipUpdateEventArgs change, ClipElementUI clip, CancellationToken ct)
        => CommitProjectedEditAsync(editing, ProjectEditKind.SetEffectGraph, draft, change, new
        {
            ClipId = clip.Id, Providers = clip.EffectProviders?.Values.Select(EffectBindingHelper.SerializeProvider).ToArray(),
            Groups = EffectGroupHelper.Read(clip.ExtraData), DynamicEffects = DynamicEffectCalculation.Enabled(clip.ExtraData),
            AllowUnresolved = true
        }, ct);

    internal ApplyDraftStateRequest CaptureEffectEdit(ClipElementUI clip)
        => CaptureEditingDraft(DraftImportAndExportHelper.ExportFromDraftPage(this, rebuildEffects: false), new()
        {
            SourceId = clip.Id, SourceName = clip.DisplayName, Reason = ClipUpdateReason.PropertyChanged
        }, noSave: false);

    internal async Task UpdatePreviewDraftAsync(DraftStructureJSON draft, CancellationToken cancellationToken = default,
        ClipUpdateEventArgs? change = null, bool autoSave = false, bool refreshRender = true, bool previewOnly = false)
    {
        if (ProjectEditing is not { } editing)
        {
            if (refreshRender) await previewer.UpdateDraft(draft, cancellationToken);
            return;
        }
        bool noSave = IsReadonly || (change?.NoSave ?? !autoSave);
        if (!noSave) UpdateProjectSaveMetadata();
        var request = CaptureEditingDraft(draft, change, noSave, autoSave, previewOnly || change is null && !autoSave);
        if (IsSessionSlave && !noSave && !request.PreviewOnly)
        {
            await EnsureEditingSessionIdentityAsync(editing, cancellationToken);
            var scopedIds = ComputeScopedClipIdsForSlave(draft, change);
            if (scopedIds.Count == 0)
            {
                if (refreshRender && GetEditingVersion() is { } currentVer)
                    await SyncPreviewFromEditingAsync(currentVer, draft, cancellationToken);
                return;
            }
            request.ScopedClipIds = scopedIds;
            request.ClipLengths = request.ClipLengths.Where(l => scopedIds.Contains(l.Id)).ToList();
        }
        EditingRevision version;
        using (BeginLocalEditingMutation())
        {
            version = await editing.ApplyDraftStateAsync(request, cancellationToken);
            InitializeEditingVersion(version);
            if (request.ScopedClipIds.Count > 0)
                RecordKnownServerClipIds(request.ScopedClipIds);
        }
        if (!noSave) ScheduleHistoryRefreshAfterEdit(editing, version, autoSave ? 3000 : 600);
        if (refreshRender) await SyncPreviewFromEditingAsync(version, draft, cancellationToken);
    }

    private uint GetEditingRenderDuration(DraftStructureJSON draft)
    {
        if (!draft.Clips.Any(c => c.ClipType == ClipMode.MarkingClip)) return draft.Duration;
        ulong duration = 0;
        foreach (var clip in draft.Clips.Where(c => c.ClipType != ClipMode.MarkingClip))
        {
            var range = Clips.TryGetValue(clip.Id, out var element) ? GetClipFrameRange(element)
                : (Start: clip.StartFrame, Duration: clip.Duration);
            ulong end = (ulong)range.Start + range.Duration;
            duration = Math.Max(duration, end <= uint.MaxValue ? end : (ulong)range.Start + 1);
        }
        return (uint)Math.Min(duration, uint.MaxValue);
    }

    private async Task SyncPreviewFromEditingAsync(EditingRevision version, DraftStructureJSON draft, CancellationToken ct)
    {
        var previousSources = _remoteProjectSession?.CachedSources;
        var renderDraft = new DraftStructureJSON
        {
            Clips = draft.Clips.Where(c => c.ClipType != ClipMode.MarkingClip).ToArray(),
            SoundTracks = draft.SoundTracks, MutedTracks = draft.MutedTracks, AudioDuration = draft.AudioDuration,
            Duration = GetEditingRenderDuration(draft), ProjectSettings = draft.ProjectSettings
        };
        await previewer.SyncFromEditingAsync(version, renderDraft, ct);
        if (_remoteProjectSession?.CachedSources is not { } sources || ReferenceEquals(previousSources, sources)) return;
        await Dispatcher.DispatchAsync(() =>
        {
            if (AlreadyDisappeared) return;
            foreach (var clip in Clips.Values)
            {
                if (clip.ClipType is not (ClipMode.VideoClip or ClipMode.PhotoClip) || clip.SourcePath is not { } source ||
                    previousSources?.GetValueOrDefault(source) == sources.GetValueOrDefault(source)) continue;
                ApplyClipPreview(clip);
                StartPerClipThumbGeneration(clip);
            }
        });
    }

    private async Task RefreshHistoryAfterSaveAsync(EditingClient editing, EditingRevision applied, int delay)
    {
        try
        {
            await Task.Delay(delay + 75);
            if (AlreadyDisappeared || GetEditingVersion()?.SessionId != applied.SessionId) return;
            var version = await editing.GetRevisionAsync();
            await Dispatcher.DispatchAsync(() =>
            {
                if (AlreadyDisappeared || Volatile.Read(ref _activeEditingMutations) > 0) return;
                if (GetEditingVersion() is not { } current
                    || current.SessionId != version.SessionId || current.Revision > version.Revision
                    || EditingRevision.HasExternalContentChange(current, version)) return;
                var snapshotChanged = CurrentSnapshotID != version.SnapshotId || current.IsDirty != version.IsDirty;
                if (!snapshotChanged && version.Revision == current.Revision) return;
                InitializeEditingVersion(version);
                if (!version.IsDirty && !version.Resumed && saveLocker.CurrentCount > 0 && _remoteSaveCancellation is null)
                    _workspace.GetModule<ProjectModule>().MarkClean();
                if (snapshotChanged) MarkHistoryPanelDirty();
            });
        }
        catch (Exception ex)
        {
            if (!AlreadyDisappeared) Log(ex, "Refresh editing history", this);
        }
    }

    private void MarkHistoryPanelDirty()
    {
        _historyPanelDirty = true;
        if (MainMultiWindowView.Children.Contains(HistorySubWindow))
        {
            RefreshHistorySubWindowContent();
        }
    }

    private void RefreshHistorySubWindowContent()
    {
        try
        {
            HistorySubWindow.Content = new DraftSettingPage(this, historyOnly: true).HistoryTabContent;
            _historyPanelDirty = false;
        }
        catch (Exception ex)
        {
            Log(ex, "refresh history panel", this);
        }
    }


    private async void PlayheadTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            // RulerLayout and PlayheadLine are both children of LowerContent, so the ruler's
            // local X is also the playhead's viewport X. Keep this conversion entirely in the
            // timeline window's coordinate space: a floating MultiWindowItem may be translated
            // relative to the page, and including that page offset would turn window movement
            // into an apparent timeline offset.
            var p = e.GetPosition(RulerLayout);
            if (p is null || p.Value.X < TrackHeadLayout.Width) return;

            double timelineX = p.Value.X - TrackHeadLayout.Width + TimelineScrollView.ScrollX;
            if (timelineX >= 0)
            {
                // Clip edges and the snap grid are expressed in timeline-content coordinates,
                // not viewport/page coordinates.
                double snappedTimelineX = SnapPixels(timelineX);
                var duration = EditPixelToFrame(snappedTimelineX);
                _currentFrame = duration;
                SyncClipEditorCurrentFrame();
                UpdatePlayheadPosition();
                CurrentPlayheadLabel.Text = $"{TimeSpan.FromSeconds(duration * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";

                // Debounce overlapping clicks so only the latest playhead position is rendered. The
                // playhead/label above already moved synchronously; RenderOneFrame additionally
                // supersedes any in-flight render so a burst of clicks can never wedge the preview.
                _movePlayheadDebounceCts?.Cancel();
                _movePlayheadDebounceCts = new CancellationTokenSource();
                var renderToken = _movePlayheadDebounceCts.Token;
                try
                {
                    await Task.Delay(120, renderToken);
                    if (!renderToken.IsCancellationRequested)
                    {
                        await RenderOneFrame(duration);
                    }
                }
                catch (TaskCanceledException) { }
            }
        }
        catch (Exception ex)
        {
            Log(ex, "playhead tap", this);
        }
    }

    private double _playheadDragStartX;

    private async void PlayheadPanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        try
        {
            switch (e.StatusType)
            {
                case GestureStatus.Started:
                    _playheadDragStartX = FrameToPixel((uint)_currentFrame);
                    _movePlayheadDebounceCts?.Cancel();
                    break;
                case GestureStatus.Running:
                    var timelineX = SnapPixels(_playheadDragStartX + e.TotalX);
                    _currentFrame = Math.Min(EditPixelToFrame(timelineX), ProjectDuration);
                    SyncClipEditorCurrentFrame();
                    UpdatePlayheadPosition();
                    CurrentPlayheadLabel.Text = $"{TimeSpan.FromSeconds(_currentFrame * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";
                    break;
                case GestureStatus.Completed:
                case GestureStatus.Canceled:
                    await RenderOneFrame((uint)_currentFrame);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log(ex, "playhead drag", this);
        }
    }

    private void TimelineScrollView_Scrolled(object sender, ScrolledEventArgs e)
    {
        if (AlreadyDisappeared) return;
        UpdatePlayheadPosition(e.ScrollX);
        RulerLayout.Invalidate();
        NotifyClipPreviewsScrollChanged(e.ScrollX);
    }

    private void NotifyClipPreviewsScrollChanged(double scrollX)
    {
#if DIAGHUB_ENABLE_TRACE_SYSTEM
        using var scrollMark = new UserMarkRange("Timeline.ScrollPreviews", $"scrollX={scrollX}, previews={_activeClipPreviews.Count}");
#endif
        ScheduleClipPreviewViewportUpdate();
    }

    private async Task MovePlayhead(int deltaFrames)
    {
        var targetFrame = _currentFrame + deltaFrames;
        if (targetFrame < 0) targetFrame = 0;
        _currentFrame = targetFrame;
        SyncClipEditorCurrentFrame();

        UpdatePlayheadPosition();
        CurrentPlayheadLabel.Text = $"{TimeSpan.FromSeconds(_currentFrame * SecondsPerFrame):mm\\:ss\\.ff} / {TimeSpan.FromSeconds(ProjectDuration * SecondsPerFrame):mm\\:ss\\.ff}";

        var timeX = FrameToPixel((uint)_currentFrame);

        // Auto Scroll
        var scrollX = TimelineScrollView.ScrollX;
        var viewportWidth = TimelineScrollView.Width;

        if (viewportWidth > 0)
        {
            double margin = 50;

            if (timeX < scrollX + margin)
            {
                await TimelineScrollView.ScrollToAsync(Math.Max(0, timeX - margin), 0, true);
                // After scrolling, the playhead position (overlay) needs update? 
                // The ScrollView.Scrolled event usually handles this, but calling it manually ensures sync.
                UpdatePlayheadPosition();
            }
            else if (timeX > scrollX + viewportWidth - margin)
            {
                await TimelineScrollView.ScrollToAsync(timeX - viewportWidth + margin, 0, true);
                UpdatePlayheadPosition();
            }
        }

        // Render Logic
        _movePlayheadDebounceCts?.Cancel();

        if (previewer.IsFrameRendered((uint)_currentFrame))
        {
            await RenderOneFrame((uint)_currentFrame);
        }
        else
        {
            _movePlayheadDebounceCts = new CancellationTokenSource();
            var token = _movePlayheadDebounceCts.Token;
            try
            {
                await Task.Delay(200, token);
                if (!token.IsCancellationRequested)
                {
                    await RenderOneFrame((uint)_currentFrame);
                }
            }
            catch (TaskCanceledException) { }
        }
    }

    private void UpdatePlayheadPosition() => UpdatePlayheadPosition(TimelineScrollView.ScrollX);

    private void UpdatePlayheadPosition(double scrollX)
    {
        if (IsPreviewForm)
        {
            UpdatePreviewFormPlaybackControls();
            return;
        }
        double timeX = FrameToPixel((uint)_currentFrame);
        double screenX = timeX + TrackHeadLayout.Width - scrollX;
        PlayheadLine.TranslationX = screenX;
    }

    private void UpdatePlayheadHeight()
    {
        PlayheadLine.HeightRequest = Math.Max(0, RulerLayout.Height) + Math.Max(0, TracksAndClipsLayout.Height);
    }

    public void UpdateTimelineWidth()
    {
        if (!Inited) return;
        double maxPixel = 0;
        foreach (var clip in Clips.Values)
        {
            if (clip.IsGhost || clip.IsShadow || clip.IsExtraDataOptionIsTrue("ExtendToWholeDraft")) continue;
            var range = GetClipFrameRange(clip);
            double end = ((double)range.Start + range.Duration) / (FramePerPixel * tracksZoomOffest);
            if (end > maxPixel) maxPixel = end;
        }
        foreach (var annotation in ReadAnnotations())
        {
            double end = FrameToPixel(annotation.Frame) + 24;
            if (end > maxPixel) maxPixel = end;
        }

        ProjectDuration = GetTimelineDuration();
        UpdatePreviewFormPlaybackControls();
        maxPixel += 50;

        double minWidth = Math.Max(1000d, Window?.Width ?? 2000 + 200);
        if (maxPixel < minWidth) maxPixel = minWidth;

        TimelineContentLayout.WidthRequest = maxPixel;
        RulerLayout.Invalidate();
        RefreshAnnotationMarkers();

        // 更新所有ext endToWholeDraft的clips，使其能延伸到整个项目
        UpdateAllExtendToWholeDraftClips();
        InvalidateClipPreviewViewport();
    }

    [DebuggerNonUserCode()] //too annoying in step-through debugging
    internal IClip? GetLoadedClipInstance(Guid clipId)
    {
        return previewer?.Clips?.FirstOrDefault(c => c.Id == clipId);
    }

    internal IClip? GetOrCreateClipInstance(ClipElementUI element)
    {
        if (GetLoadedClipInstance(element.Id) is IClip c) return c;
        try
        {
            return PluginManager.CreateClip(JsonSerializer.SerializeToElement(DraftImportAndExportHelper.ExportClipElementFromDraftPage(this, element)));
        }
        catch (Exception ex)
        {
            Log(ex, $"Create clip instance for {element.Id} failed", this);
            return null;
        }
    }

    [DebuggerNonUserCode()]
    private IClip? OnGetClipInstanceCallback(ClipElementUI element) => GetOrCreateClipInstance(element);

    #endregion

    #region save, undo and redo
    public Task Save(bool noSlot = false, ClipUpdateEventArgs? args = null, bool throwOnFailure = false)
        => SaveCoreAsync(noSlot, args, throwOnFailure);

    private async Task SaveCoreAsync(bool noSlot, ClipUpdateEventArgs? args, bool throwOnFailure,
        DraftStructureJSON? preparedDraft = null)
    {
        throwOnFailure |= IsGuiRpcRequest || args?.Operator == ClipChangeOperatorKind.ExternalRPC;
        if (_guiBatch is not null) return;
        if (string.IsNullOrEmpty(WorkingPath) || IsReadonly)
        {
            var message = IsReadonly ? Localized.DraftPage_CannotSave_Readonly : Localized.DraftPage_CannotSave_NoPath;
            if (throwOnFailure) throw new InvalidOperationException(message);
            SetStateFail(message);
            return;
        }

        await saveLocker.WaitAsync();
        try
        {
            if (noSlot && !IsRemoteProject) await Task.Run(SaveProjectThumbnailBeforeExit);
            DraftStructureJSON draft = null!;
            List<AssetItem> assets = null!;
            ApplyDraftStateRequest? state = null;
            await Dispatcher.DispatchAsync(() =>
            {
                UpdateProjectSaveMetadata();
                draft = preparedDraft ?? DraftImportAndExportHelper.ExportFromDraftPage(this);
                draft.ProjectSettings = ProjectSettingsSnapshot.Capture(ProjectInfo);
                assets = Assets.Values.ToList();
                if (ProjectEditing is not null)
                    state = CaptureEditingDraft(draft, args, noSave: true);
            });
            _workspace.GetModule<TimelineModule>().ResetDraft(draft);
            _workspace.GetModule<AssetModule>().Reset(assets);

            var editing = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
            if (IsSessionSlave && state is not null)
            {
                await EnsureEditingSessionIdentityAsync(editing, CancellationToken.None);
                var scopedIds = ComputeScopedClipIdsForSlave(draft, args);
                if (scopedIds.Count > 0)
                {
                    state.ScopedClipIds = scopedIds;
                    state.ClipLengths = state.ClipLengths.Where(l => scopedIds.Contains(l.Id)).ToList();
                }
                else
                {
                    if (!HasDirtySelfClipLock()) _workspace.GetModule<ProjectModule>().MarkClean();
                    return;
                }
            }
            EditingRevision version;
            using (BeginLocalEditingMutation())
            {
                version = await editing.SaveProjectAsync(new() { State = state, NoSlot = noSlot, OnBehalfOfSessionId = ActingEditingSessionId });
                InitializeEditingVersion(version);
            }
            ProjectInfo.NormallyExited = !version.IsDirty;
            ProjectInfo.LastChanged = DateTime.Now;
            ProjectDuration = draft.Duration;
            if (IsSessionSlave || _remoteProjectSession?.IsLocalDaemon == true)
            {
                if (HasDirtySelfClipLock()) _workspace.GetModule<ProjectModule>().MarkDirty(args?.ToString() ?? string.Empty);
                else _workspace.GetModule<ProjectModule>().MarkClean();
            }
            else if (version.IsDirty) _workspace.GetModule<ProjectModule>().MarkDirty(args?.ToString() ?? string.Empty);
            else _workspace.GetModule<ProjectModule>().MarkClean();
            if (!AlreadyDisappeared) _workspaceWindowHost.SaveLayout();
            MarkHistoryPanelDirty();
            if (!IsRemoteProject) DraftImportAndExportHelper.EnsureProjectDirectoryShellIntegration(WorkingPath);
        }
        catch (Exception ex)
        {
            Log(ex, "saving draft failed", this);
            if (throwOnFailure) throw;
            SetStateFail(Localized.DraftPage_CannotSave_Exception(ex));
        }
        finally { saveLocker.Release(); }
    }

    private void UpdateProjectSaveMetadata()
    {
        ProjectInfo.LastOpenAPIBaseVersion = IPluginBase.CurrentPluginAPIVersion;
        ProjectInfo.LastOpenAppVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0.0";
        ProjectInfo.LastOpenAppName = MauiProgram.AssemblyName;
        ProjectInfo.LastOpenAppIdentifier = MauiProgram.AppIdentifier;
        if (ClipEditor is null || IsRemoteProject) return;
        ProjectInfo.Properties["InteractableEditor_LockLayout"] = ClipEditor.LockLayout.ToString();
        ProjectInfo.Properties["InteractableEditor_EnableSnapping"] = ClipEditor.EnableSnapping.ToString();
        ProjectInfo.Properties["InteractableEditor_DisallowClipOutOfBounds"] = ClipEditor.DisallowClipOutOfBounds.ToString();
        ProjectInfo.Properties["InteractableEditor_ShowReferenceLines"] = ClipEditor.ShowReferenceLines.ToString();
        ProjectInfo.Properties["InteractableEditor_EnableKeyframeRecording"] = ClipEditor.EnableKeyframeRecording.ToString();
    }

    private Task UndoChanges() => NavigateHistoryFromUiAsync(EditingOperation.Undo);
    private Task RedoChanges() => NavigateHistoryFromUiAsync(EditingOperation.Redo);

    private async Task NavigateHistoryFromUiAsync(EditingOperation operation)
    {
        if (IsSyncCooldown()) return;
        SetSyncCooldown();
        await NavigateHistoryAsync(operation);
    }

    internal async Task<HistoryGraphResponse> GetEditingHistoryGraphAsync()
    {
        if (ProjectEditing is not { } editing) return new();
        return await editing.GetHistoryGraphAsync().ConfigureAwait(false);
    }

    internal async Task DeleteEditingSnapshotsAsync(IEnumerable<Guid> ids)
    {
        var editing = ProjectEditing ?? throw new InvalidOperationException("Editing RPC is unavailable.");
        using (BeginLocalEditingMutation())
        {
            InitializeEditingVersion(await editing.DeleteSnapshotsAsync(ids));
        }
        MarkHistoryPanelDirty();
    }

    /// <summary>
    /// Registers an <see cref="IHistoryGraphProvider"/> for this DraftPage session.
    /// The provider's <see cref="IHistoryGraphProvider.CurrentSnapshotChanged"/> event
    /// is raised when <see cref="ApplySlot"/> applies a new snapshot.
    /// </summary>
    public void RegisterHistoryProvider(IHistoryGraphProvider provider)
    {
        _activeHistoryProvider = provider;
    }

    public async Task ApplySlot(Guid snapshotId)
        => await NavigateHistoryAsync(EditingOperation.RestoreSnapshot, snapshotId, IsGuiRpcRequest);

    internal async Task<ProjectHistoryState> NavigateHistoryAsync(EditingOperation operation, Guid snapshotId = default,
        bool throwOnFailure = false, CancellationToken cancellationToken = default)
    {
        await saveLocker.WaitAsync(cancellationToken);
        try
        {
            if (ProjectEditing is not { } editing) throw new InvalidOperationException("Editing history is unavailable.");
            EditingProjectState state;
            DraftStructureJSON draftJson;
            List<AssetItem> assets;
            using (BeginLocalEditingMutation())
            {
                var version = operation switch
                {
                    EditingOperation.Undo => await editing.UndoAsync(cancellationToken),
                    EditingOperation.Redo => await editing.RedoAsync(cancellationToken),
                    _ => await editing.RestoreSnapshotAsync(snapshotId, cancellationToken)
                };
                if (!version.Changed)
                {
                    if (throwOnFailure && operation != EditingOperation.RestoreSnapshot)
                        throw new InvalidOperationException(operation == EditingOperation.Undo
                            ? "No earlier project history snapshot is available." : "No later project history snapshot is available.");
                    SetStateOK(Localized.DraftPage_RedoAndUndo_NoMoreSlots);
                    return (await editing.GetProjectHistoryAsync(cancellationToken)).State;
                }

                state = await editing.GetProjectStateAsync(cancellationToken);
                draftJson = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, savingOpts)!;
                assets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, savingOpts)!;
                draftJson.ProjectSettings?.ApplyTo(ProjectInfo);
                InitializeEditingVersion(state.Version, draftJson.ChangeReason);
            }
            previewer.ProjectJson = JsonSerializer.Serialize(ProjectInfo, savingOpts);
            (var clips, _) = DraftImportAndExportHelper.ImportFromJSON(draftJson, ProjectInfo);
            Clips = new ConcurrentDictionary<Guid, ClipElementUI>(clips);
            Assets = new ConcurrentDictionary<string, AssetItem>(assets.ToDictionary((a) => a.AssetId ?? $"unknown+{Random.Shared.Next()}", (a) => a));
            ClipEditor.SetAssets(Assets);

            foreach (var item in Tracks)
            {
                var t = item.Value;
                while (t.Children.Count > 0)
                {
                    t.Children.RemoveAt(0);
                }
            }

            foreach (var kv in Clips.OrderBy(kv => kv.Value.origTrack ?? 0).ThenBy(kv => kv.Value.origX))
            {
                var item = kv.Value;
                int t = item.origTrack ?? 0;
                if (!Tracks.ContainsKey(t)) AddATrack(t);
                RegisterClip(item, false);
                AddAClip(item, false);
            }

            RestoreMutedTracks(draftJson);
            _workspace.GetModule<TimelineModule>().ResetDraft(draftJson);
            NormalizeLoadedClipFrameSemantics();
            EnsureContinuousTrackIndices();
            await UpdateAdjacencyForTrack();
            UpdateTimelineWidth();
            await ClipEditor.UpdateClips(Clips);
            await RefreshRestoredSelectionAsync();
            _workspace.GetModule<AssetModule>().Reset(assets);
            _workspace.GetModule<ProjectModule>().MarkDirty("Sync changes");
            _activeHistoryProvider?.NotifyExternalSnapshotChanged();
            RefreshHistorySubWindowContent();
            await DraftChangedAsync(this, new() { DetailInfo = "Sync changes", NoSave = true }, throwOnFailure, cancellationToken);
            SetStateOK(Localized.DraftPage_RedoAndUndo_Success(draftJson.SavedAt));
            return (await editing.GetProjectHistoryAsync(cancellationToken)).State;
        }
        catch (Exception ex) when (!throwOnFailure)
        {
            Log(ex, "Apply editing history snapshot", this);
            SetStateOK(Localized.DraftPage_RedoAndUndo_Failed);
            return new() { CurrentSnapshotId = CurrentSnapshotID };
        }
        finally { saveLocker.Release(); }
    }

    private bool IsSyncCooldown() => DateTime.Now - lastSyncTime < SyncCooldown;
    private void SetSyncCooldown() => lastSyncTime = DateTime.Now;


    #endregion


    /// <summary>
    /// Applies project state written by external editing RPC clients to the local editor UI.
    /// Local GUI edits are mirrored into the editing server and therefore never look external:
    /// their revisions are recorded by <see cref="InitializeEditingVersion"/> before this loop runs.
    /// </summary>
    private async Task MonitorLocalEditingChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(750, cancellationToken).ConfigureAwait(false);
                if (AlreadyDisappeared || IsRemoteProject) return;
                if (Volatile.Read(ref _activeEditingMutations) > 0) continue;
                if (ProjectEditing is not { } editing || GetEditingVersion() is not { } current) continue;
                if (IsGuiRpcRequest || _guiBatch is not null || IsGuiBatchOverlayVisible) continue;

                EditingRevision latest;
                try
                {
                    latest = await editing.GetRevisionAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    Log(ex, "Poll local editing revision", this);
                    await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (Volatile.Read(ref _activeEditingMutations) > 0) continue;
                if (!_clipLocksLoaded || (latest.LockRevision > 0 && latest.LockRevision != _knownLockRevision))
                {
                    await RefreshClipLocksAsync(latest.LockRevision, cancellationToken).ConfigureAwait(false);
                }
                if (saveLocker.CurrentCount == 0 || _workspace.GetModule<ProjectModule>().IsDirty) continue;
                current = GetEditingVersion();
                if (current is null || latest.SessionId != current.SessionId) continue;
                if (!EditingRevision.HasExternalContentChange(current, latest))
                {
                    if (latest.Revision > current.Revision || current.SnapshotId != latest.SnapshotId || current.IsDirty != latest.IsDirty)
                    {
                        await Dispatcher.DispatchAsync(() =>
                        {
                            if (AlreadyDisappeared || IsRemoteProject || Volatile.Read(ref _activeEditingMutations) > 0) return;
                            if (GetEditingVersion() is not { } active || active.SessionId != latest.SessionId
                                || latest.Revision < active.Revision || EditingRevision.HasExternalContentChange(active, latest)) return;
                            bool snapshotChanged = CurrentSnapshotID != latest.SnapshotId || active.IsDirty != latest.IsDirty;
                            InitializeEditingVersion(latest);
                            if (!latest.IsDirty && !latest.Resumed && active.IsDirty && saveLocker.CurrentCount > 0)
                                _workspace.GetModule<ProjectModule>().MarkClean();
                            if (snapshotChanged) MarkHistoryPanelDirty();
                        });
                    }
                    continue;
                }
                var state = await editing.GetProjectStateAsync(cancellationToken).ConfigureAwait(false);
                var draft = JsonSerializer.Deserialize<DraftStructureJSON>(state.TimelineJson, savingOpts)!;
                var project = JsonSerializer.Deserialize<ProjectJSONStructure>(state.ProjectJson, savingOpts)!;
                var assets = JsonSerializer.Deserialize<List<AssetItem>>(state.AssetsJson, savingOpts)!;
                var tracks = draft.Clips.Select(clip => (int)clip.LayerIndex)
                    .Concat(draft.SoundTracks.Select(track => (int)track.LayerIndex)).ToHashSet();
                await Dispatcher.DispatchAsync(async () =>
                {
                    if (AlreadyDisappeared || IsRemoteProject || IsGuiRpcRequest || _guiBatch is not null || IsGuiBatchOverlayVisible) return;
                    if (saveLocker.CurrentCount == 0 || _workspace.GetModule<ProjectModule>().IsDirty) return;
                    if (Volatile.Read(ref _activeEditingMutations) > 0) return;
                    if (GetEditingVersion() is { } applied && applied.SessionId == latest.SessionId
                        && !EditingRevision.HasExternalContentChange(applied, latest)) return;
                    try
                    {
                        ProjectInfo.LastChanged = project.LastChanged;
                        ProjectInfo.NormallyExited = project.NormallyExited;
                        ProjectInfo.PluginUsed = project.PluginUsed;
                        await ApplyGuiBatchDataToUiAsync(draft, project,
                            assets.Where(asset => asset.AssetId is not null).ToDictionary(asset => asset.AssetId!), tracks);
                        ApplyAllClipLockVisuals();
                        InitializeEditingVersion(state.Version);
                        if (state.Version is { IsDirty: false }) _workspace.GetModule<ProjectModule>().MarkClean();
                        MarkHistoryPanelDirty();
                        SetStatusText(string.Empty);
                        await RefreshPreviewFromCurrentProviderAsync();
                        Log($"Applied external editing revision {state.Version?.Revision} to the editor UI.");
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        Log(ex, "Apply external editing state", this);
                        SetStateFail(Localized._ExceptionTemplate(ex));
                    }
                });
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { Log(ex, "Monitor local editing changes", this); }
    }
}
