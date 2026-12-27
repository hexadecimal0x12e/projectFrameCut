using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using projectFrameCut.Editing;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Rpc;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.RPCProtocol;

public sealed class NamedPipeRenderServer(IRenderService service, bool allowAdditionalPipes = false, string? requestDirectory = null, Func<string, bool, NamedPipeServerStream>? additionalPipeFactory = null, Func<bool>? externalPipeSingleConnection = null, Func<bool>? externalRpcAllowed = null, Func<bool>? externalSourcesAllowed = null, Func<string, string[], NamedPipeServerStream>? externalRequestPipeFactory = null, Func<string, NamedPipeServerStream>? unauthorizedStaticIdPipeFactory = null) : NamedPipeRpcServer(service, delegate(Exception ex, string message)
{
	Logger.Log(ex, message);
})
{
	private sealed class AdditionalPipeHost(NamedPipeRenderServer server, IRenderService service, CancellationToken cancellationToken, string? requestDirectory, Func<string, bool, NamedPipeServerStream>? additionalPipeFactory, Func<bool>? externalPipeSingleConnection, Func<bool> externalRpcAllowed, Func<bool> externalSourcesAllowed, bool allowTestingBackendCrash, Func<string, string[], NamedPipeServerStream>? externalRequestPipeFactory, Func<string, NamedPipeServerStream>? unauthorizedStaticIdPipeFactory) : IRenderService, IRpcDispatcher, IAsyncDisposable, IExternalRpcAuthorizationHost
	{
		private sealed class ExternalVideoSourcePipeService(AdditionalPipeHost host, IRenderService inner, Guid clientId, string clientName) : IRenderService, IRpcDispatcher, IExternalVideoSourceConnectionHost, IRenderConnectionObserver
		{
			public void Connected(string connectedClientId)
			{
				(inner as IRenderConnectionObserver)?.Connected(connectedClientId);
			}

			public ValueTask DisconnectedAsync(Guid connectionId)
			{
				return (inner as IRenderConnectionObserver)?.DisconnectedAsync(connectionId) ?? ValueTask.CompletedTask;
			}

			public IDisposable Connect(string connectedClientId, Func<RenderRequestEnvelope, CancellationToken, ValueTask<RenderResponseEnvelope>> callback)
			{
				if (!string.Equals(connectedClientId, clientId.ToString("D"), StringComparison.OrdinalIgnoreCase))
				{
					throw new UnauthorizedAccessException("External RPC client ID does not match its authorization.");
				}
				return new ExternalSourceConnection(ExternalVideoSourceRegistry.Connect(clientId, clientName, callback, () => host.AreExternalSourcesAllowed(clientId)), ExternalAudioSourceRegistry.Connect(clientId, clientName, callback, () => host.AreExternalSourcesAllowed(clientId)), ExternalMaskSourceRegistry.Connect(clientId, clientName, callback, () => host.AreExternalSourcesAllowed(clientId)));
			}

			public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default(CancellationToken))
			{
				RenderOperation operation = request.Operation;
				if (((uint)(operation - 21) <= 1u || (uint)(operation - 47) <= 1u || (uint)(operation - 54) <= 3u) ? true : false)
				{
					return await host.DispatchAsync(request, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				}
				RenderResponseEnvelope renderResponseEnvelope = await inner.DispatchAsync(request, cancellationToken).ConfigureAwait(continueOnCapturedContext: false);
				if (request.Operation == RenderOperation.GetCapabilities && renderResponseEnvelope.Error == null)
				{
					RenderCapabilities renderCapabilities = RenderRpcSerializer.Deserialize<RenderCapabilities>(renderResponseEnvelope.Payload);
					renderCapabilities.Operations.Add("RegisterExternalVideoSources");
					renderCapabilities.Operations.Add("UnregisterExternalVideoSources");
					renderCapabilities.Operations.Add("RegisterExternalAudioSources");
					renderCapabilities.Operations.Add("UnregisterExternalAudioSources");
					renderCapabilities.Operations.Add("RegisterExternalMaskSources");
					renderCapabilities.Operations.Add("UnregisterExternalMaskSources");
					renderCapabilities.Operations.Add("ListExternalMaskSources");
					renderCapabilities.Operations.Add("ExternalMaskSourceProcess");
					renderResponseEnvelope.Payload = RenderRpcSerializer.Serialize(renderCapabilities);
				}
				return renderResponseEnvelope;
			}
		}

		private sealed class ExternalSourceConnection(IDisposable video, IDisposable audio, IDisposable mask) : IDisposable
		{
			public void Dispose()
			{
				try
				{
					mask.Dispose();
				}
				finally
				{
					try
					{
						audio.Dispose();
					}
					finally
					{
						video.Dispose();
					}
				}
			}
		}

		private sealed class ExternalRpcMetadataPipeService(IRenderService inner, string clientName) : IRenderService, IRpcDispatcher, IRenderConnectionObserver
		{
			public void Connected(string _)
			{
				(inner as IRenderConnectionObserver)?.Connected(clientName);
			}

			public ValueTask DisconnectedAsync(Guid connectionId)
			{
				return (inner as IRenderConnectionObserver)?.DisconnectedAsync(connectionId) ?? ValueTask.CompletedTask;
			}

			public ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken cancellationToken = default(CancellationToken))
			{
				if (request.Operation == RenderOperation.InvokeGuiProject)
				{
					GuiProjectRequest guiProjectRequest = RenderRpcSerializer.Deserialize<GuiProjectRequest>(request.Payload);
					guiProjectRequest.ClientName = clientName;
					request.Payload = RenderRpcSerializer.Serialize(guiProjectRequest);
				}
				return inner.DispatchAsync(request, cancellationToken);
			}
		}

		private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

		private readonly Lock _gate = new Lock();

		private readonly List<Task> _listeners = new List<Task>();

		private readonly ConcurrentDictionary<string, CancellationTokenSource> _pipeLifetimes = new ConcurrentDictionary<string, CancellationTokenSource>();

		private readonly ExternalRpcRequestBroker? _requests = ((requestDirectory == null) ? null : new ExternalRpcRequestBroker(requestDirectory, Array.Empty<ExternalRpcClientAuthorization>(), cancellationToken, externalRpcAllowed));

		private IReadOnlyDictionary<Guid, ExternalRpcClientAuthorization> _authorizations = new Dictionary<Guid, ExternalRpcClientAuthorization>();

		private bool _disposed;

		private readonly GuiProjectBroker _gui = new GuiProjectBroker((service as RenderBackendService)?.Editing);

		public async ValueTask<RenderResponseEnvelope> DispatchAsync(RenderRequestEnvelope request, CancellationToken ct = default(CancellationToken))
		{
			RenderOperation operation = request.Operation;
			if (operation == RenderOperation.CreateAdditionalPipe || operation == RenderOperation.ResolveExternalRpcRequest || operation == RenderOperation.CreateGuiProjectPipe)
			{
				// Unauthorized static-ID pipes are explicitly opened by the local GUI for automation;
				// they bypass the external RPC policy switch.
				var allowUnauthorizedStaticIdPipe = operation == RenderOperation.CreateGuiProjectPipe
					&& RenderRpcSerializer.Deserialize<CreateGuiProjectPipeRequest>(request.Payload).AllowUnauthorizedStaticIdPipe;
				if (!allowUnauthorizedStaticIdPipe) ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed());
			}
			if (request.ProtocolVersion < 2 || request.ProtocolVersion > 2)
			{
				throw new ArgumentException("Unsupported render protocol version.");
			}
			if (allowTestingBackendCrash && request.Operation == RenderOperation.TestingBackendCrash)
			{
				Environment.FailFast("TestingBackendCrash requested.");
			}
			if (request.Operation == RenderOperation.ForceCollect)
			{
				Logger.Log("ForceCollect requested.");
				long totalMemory = GC.GetTotalMemory(forceFullCollection: false);
				if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
				{
					GCLargeObjectHeapCompactionMode largeObjectHeapCompactionMode = GCSettings.LargeObjectHeapCompactionMode;
					GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
					GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
					GC.WaitForPendingFinalizers();
					GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
					GC.WaitForPendingFinalizers();
					GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
					GC.WaitForPendingFinalizers();
					GCSettings.LargeObjectHeapCompactionMode = largeObjectHeapCompactionMode;
				}
				else
				{
					GC.Collect();
					GC.WaitForPendingFinalizers();
					GC.Collect();
					GC.WaitForPendingFinalizers();
					GC.Collect();
					GC.WaitForPendingFinalizers();
				}
				long totalMemory2 = GC.GetTotalMemory(forceFullCollection: false);
				Logger.Log($"ForceCollect done. Memory before: {totalMemory:N0} bytes, after: {totalMemory2:N0} bytes, reclaimed: {totalMemory - totalMemory2:N0} bytes.");
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
				};
			}
			operation = request.Operation;
			if (((uint)(operation - 30) <= 3u || operation == RenderOperation.CreateGuiProjectPipe) ? true : false)
			{
				if (request.Operation == RenderOperation.CompleteGuiProjectWork)
				{
					_gui.Complete(RenderRpcSerializer.Deserialize<GuiProjectResult>(request.Payload), request.ClientId);
					return new RenderResponseEnvelope
					{
						RequestId = request.RequestId,
						Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
					};
				}
				CreateGuiProjectPipeRequest createGuiProjectPipeRequest = ((request.Operation == RenderOperation.CreateGuiProjectPipe) ? RenderRpcSerializer.Deserialize<CreateGuiProjectPipeRequest>(request.Payload) : new CreateGuiProjectPipeRequest
				{
					SessionId = RenderRpcSerializer.Deserialize<GuiProjectSession>(request.Payload).SessionId
				});
				if (request.Operation == RenderOperation.RegisterGuiProject)
				{
					_gui.Register(createGuiProjectPipeRequest.SessionId, request.ClientId);
				}
				else
				{
					_gui.CheckOwner(createGuiProjectPipeRequest.SessionId, request.ClientId);
				}
				if (request.Operation == RenderOperation.UnregisterGuiProject)
				{
					_gui.Unregister(createGuiProjectPipeRequest.SessionId, request.ClientId);
				}
				if (request.Operation == RenderOperation.GetGuiProjectWork)
				{
					RenderResponseEnvelope renderResponseEnvelope = new RenderResponseEnvelope();
					renderResponseEnvelope.RequestId = request.RequestId;
					RenderResponseEnvelope renderResponseEnvelope2 = renderResponseEnvelope;
					renderResponseEnvelope2.Payload = RenderRpcSerializer.Serialize(await _gui.TakeAsync(createGuiProjectPipeRequest.SessionId, request.ClientId, ct).ConfigureAwait(continueOnCapturedContext: false));
					return renderResponseEnvelope;
				}
				if (request.Operation == RenderOperation.CreateGuiProjectPipe)
				{
					string text = (string.IsNullOrWhiteSpace(createGuiProjectPipeRequest.Token) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) : createGuiProjectPipeRequest.Token);
					CancellationToken ct2 = ct;
					Guid sessionId = createGuiProjectPipeRequest.SessionId;
					string clientName = createGuiProjectPipeRequest.ClientName;
					bool isolated = createGuiProjectPipeRequest.Isolated;
					bool suppressConnectionNotification = createGuiProjectPipeRequest.SuppressConnectionNotification;
					string token = text;
					await CreatePipeAsync(ct2, sessionId, default(Guid), clientName, isolated, null, suppressConnectionNotification, token, renderService: false, createGuiProjectPipeRequest.EditingSessionId, createGuiProjectPipeRequest.EditingSessionRole, createGuiProjectPipeRequest.AllowUnauthorizedStaticIdPipe).ConfigureAwait(continueOnCapturedContext: false);
					return new RenderResponseEnvelope
					{
						RequestId = request.RequestId,
						Payload = RenderRpcSerializer.Serialize(new CreateAdditionalPipeResponse
						{
							Token = text,
							Prefix = text
						})
					};
				}
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = ((request.Operation == RenderOperation.RegisterGuiProject) ? RenderRpcSerializer.Serialize(createGuiProjectPipeRequest) : RenderRpcSerializer.Serialize(new EmptyResponse()))
				};
			}
			operation = request.Operation;
			if (operation == RenderOperation.GetExternalRpcRequest || operation == RenderOperation.ResolveExternalRpcRequest)
			{
				if (request.ProtocolVersion < 2 || request.ProtocolVersion > 2)
				{
					throw new ArgumentException("Unsupported render protocol version.");
				}
				if (_requests == null)
				{
					throw new NotSupportedException("External RPC requests are unavailable.");
				}
				if (request.Operation == RenderOperation.GetExternalRpcRequest)
				{
					RenderResponseEnvelope renderResponseEnvelope3 = new RenderResponseEnvelope();
					renderResponseEnvelope3.RequestId = request.RequestId;
					RenderResponseEnvelope renderResponseEnvelope4 = renderResponseEnvelope3;
					renderResponseEnvelope4.Payload = RenderRpcSerializer.Serialize(await _requests.GetAsync(ct).ConfigureAwait(continueOnCapturedContext: false));
					return renderResponseEnvelope3;
				}
				ResolveExternalRpcRequest decision = RenderRpcSerializer.Deserialize<ResolveExternalRpcRequest>(request.Payload);
				if (decision.Approved)
				{
					_gui.CheckOwner(decision.GuiSessionId, request.ClientId);
				}
				EditingClient editingClient = (service as RenderBackendService)?.Editing?.Client;
				await _requests.ResolveAsync(decision, async delegate(Guid clientId, string clientName2, string[] sids, string serviceId)
				{
					if (serviceId == "editing")
					{
						if (editingClient == null)
						{
							throw new NotSupportedException("The Editing RPC backend is unavailable.");
						}
						string text2 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
						await editingClient.CreateAdditionalPipeAsync(text2, sids, ct).ConfigureAwait(continueOnCapturedContext: false);
						return (Token: text2, Editing: true);
					}
					if (serviceId == null || serviceId.Length != 0)
					{
						switch (serviceId)
						{
						case "rendering":
						case "external-source":
						case "rpc":
							break;
						default:
							goto IL_00ab;
						}
					}
					bool flag = true;
					goto IL_00ae;
					IL_00ab:
					flag = false;
					goto IL_00ae;
					IL_00ae:
					if (!flag)
					{
						throw new ArgumentException("Unsupported RPC service '" + serviceId + "'.");
					}
					if (serviceId == "" && editingClient != null)
					{
						string text3 = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
						await editingClient.CreateAdditionalPipeAsync(text3, sids, ct).ConfigureAwait(continueOnCapturedContext: false);
					try
						{
							await CreatePipeAsync(ct, Guid.Empty, clientId, clientName2, isolated: false, sids, suppressConnectionNotification: false, text3, renderService: true).ConfigureAwait(continueOnCapturedContext: false);
							return (Token: text3, Editing: true);
						}
						catch
						{
							try { await editingClient.RevokeAdditionalPipeAsync(text3, CancellationToken.None).ConfigureAwait(false); }
							catch (Exception ex) { Logger.Log(ex, "Revoke incomplete external RPC editing channel"); }
							throw;
						}
					}
					return (Token: await CreatePipeAsync(ct, decision.GuiSessionId, clientId, clientName2, isolated: false, sids, suppressConnectionNotification: false, null, serviceId == "" || serviceId == "rendering").ConfigureAwait(continueOnCapturedContext: false), Editing: false);
				}, delegate(string token3, string serviceId)
				{
					if ((serviceId == "editing" || serviceId == "") && editingClient != null)
					{
						editingClient.RevokeAdditionalPipeAsync(token3, CancellationToken.None);
					}
					if (serviceId != "editing")
					{
						RevokePipe(token3);
					}
				}, ct).ConfigureAwait(continueOnCapturedContext: false);
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
				};
			}
			if (request.Operation == RenderOperation.ListExternalVideoSourceClients)
			{
				ExternalVideoSourceClientCatalog externalVideoSourceClientCatalog = ExternalVideoSourceRegistry.ListClients();
				foreach (ExternalVideoSourceClientStatus audio in ExternalAudioSourceRegistry.ListClients().Clients)
				{
					ExternalVideoSourceClientStatus externalVideoSourceClientStatus = externalVideoSourceClientCatalog.Clients.FirstOrDefault((ExternalVideoSourceClientStatus x) => x.ClientId == audio.ClientId);
					if (externalVideoSourceClientStatus == null)
					{
						externalVideoSourceClientCatalog.Clients.Add(audio);
					}
					else
					{
						externalVideoSourceClientStatus.AudioSources = audio.AudioSources;
					}
				}
				foreach (ExternalVideoSourceClientStatus mask in ExternalMaskSourceRegistry.ListClients().Clients)
				{
					ExternalVideoSourceClientStatus externalVideoSourceClientStatus2 = externalVideoSourceClientCatalog.Clients.FirstOrDefault((ExternalVideoSourceClientStatus x) => x.ClientId == mask.ClientId);
					if (externalVideoSourceClientStatus2 == null)
					{
						externalVideoSourceClientCatalog.Clients.Add(mask);
					}
					else
					{
						externalVideoSourceClientStatus2.MaskSources = mask.MaskSources;
					}
				}
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(externalVideoSourceClientCatalog)
				};
			}
			if (request.Operation == RenderOperation.ManageExternalVideoSourceClient)
			{
				ManageExternalVideoSourceClientRequest manage = RenderRpcSerializer.Deserialize<ManageExternalVideoSourceClientRequest>(request.Payload);
				if (manage.Action == ExternalVideoSourceClientAction.Load && !ExternalVideoSourceRegistry.ListClients().Clients.Any((ExternalVideoSourceClientStatus x) => x.ClientId == manage.ClientId) && !ExternalAudioSourceRegistry.ListClients().Clients.Any((ExternalVideoSourceClientStatus x) => x.ClientId == manage.ClientId) && !ExternalMaskSourceRegistry.ListClients().Clients.Any((ExternalVideoSourceClientStatus x) => x.ClientId == manage.ClientId))
				{
					throw new InvalidOperationException("The client must register sources before loading them.");
				}
				await ExternalVideoSourceRegistry.ManageAsync(manage, ct).ConfigureAwait(continueOnCapturedContext: false);
				await ExternalAudioSourceRegistry.ManageAsync(manage, ct).ConfigureAwait(continueOnCapturedContext: false);
				await ExternalMaskSourceRegistry.ManageAsync(manage, ct).ConfigureAwait(continueOnCapturedContext: false);
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
				};
			}
			operation = request.Operation;
			if (operation == RenderOperation.RegisterExternalVideoSources || operation == RenderOperation.UnregisterExternalVideoSources || operation == RenderOperation.ListExternalVideoSources)
			{
				if (request.Operation == RenderOperation.ListExternalVideoSources)
				{
					return new RenderResponseEnvelope
					{
						RequestId = request.RequestId,
						Payload = RenderRpcSerializer.Serialize(ExternalVideoSourceRegistry.List())
					};
				}
				if (!Guid.TryParse(request.ClientId, out var result))
				{
					throw new UnauthorizedAccessException("External video source client ID is invalid.");
				}
				if (request.Operation == RenderOperation.RegisterExternalVideoSources)
				{
					await ExternalVideoSourceRegistry.RegisterAsync(result, RenderRpcSerializer.Deserialize<RegisterExternalVideoSourcesRequest>(request.Payload), ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				else
				{
					await ExternalVideoSourceRegistry.UnregisterAsync(result, ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
				};
			}
			operation = request.Operation;
			if (operation == RenderOperation.RegisterExternalAudioSources || operation == RenderOperation.UnregisterExternalAudioSources || operation == RenderOperation.ListExternalAudioSources)
			{
				if (request.Operation == RenderOperation.ListExternalAudioSources)
				{
					return new RenderResponseEnvelope
					{
						RequestId = request.RequestId,
						Payload = RenderRpcSerializer.Serialize(ExternalAudioSourceRegistry.List())
					};
				}
				if (!Guid.TryParse(request.ClientId, out var result2))
				{
					throw new UnauthorizedAccessException("External audio source client ID is invalid.");
				}
				if (request.Operation == RenderOperation.RegisterExternalAudioSources)
				{
					await ExternalAudioSourceRegistry.RegisterAsync(result2, RenderRpcSerializer.Deserialize<RegisterExternalAudioSourcesRequest>(request.Payload), ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				else
				{
					await ExternalAudioSourceRegistry.UnregisterAsync(result2, ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
				};
			}
			operation = request.Operation;
			if (operation == RenderOperation.RegisterExternalMaskSources || operation == RenderOperation.UnregisterExternalMaskSources || operation == RenderOperation.ListExternalMaskSources)
			{
				if (request.Operation == RenderOperation.ListExternalMaskSources)
				{
					return new RenderResponseEnvelope
					{
						RequestId = request.RequestId,
						Payload = RenderRpcSerializer.Serialize(ExternalMaskSourceRegistry.List())
					};
				}
				if (!Guid.TryParse(request.ClientId, out var result3))
				{
					throw new UnauthorizedAccessException("External mask source client ID is invalid.");
				}
				if (request.Operation == RenderOperation.RegisterExternalMaskSources)
				{
					await ExternalMaskSourceRegistry.RegisterAsync(result3, RenderRpcSerializer.Deserialize<RegisterExternalMaskSourcesRequest>(request.Payload), ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				else
				{
					await ExternalMaskSourceRegistry.UnregisterAsync(result3, ct).ConfigureAwait(continueOnCapturedContext: false);
				}
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Payload = RenderRpcSerializer.Serialize(new EmptyResponse())
				};
			}
			if (request.Operation == RenderOperation.ExternalMaskSourceProcess)
			{
				RenderResponseEnvelope renderResponseEnvelope5 = new RenderResponseEnvelope();
				renderResponseEnvelope5.RequestId = request.RequestId;
				RenderResponseEnvelope renderResponseEnvelope6 = renderResponseEnvelope5;
				renderResponseEnvelope6.Payload = RenderRpcSerializer.Serialize(await ExternalMaskSourceRegistry.ProcessAsync(RenderRpcSerializer.Deserialize<ExternalMaskSourceProcessRequest>(request.Payload), ct).ConfigureAwait(continueOnCapturedContext: false));
				return renderResponseEnvelope5;
			}
			if (request.Operation != RenderOperation.CreateAdditionalPipe)
			{
				RenderResponseEnvelope renderResponseEnvelope7 = await service.DispatchAsync(request, ct).ConfigureAwait(continueOnCapturedContext: false);
				if (request.Operation == RenderOperation.GetCapabilities && renderResponseEnvelope7.Error == null)
				{
					RenderCapabilities renderCapabilities = RenderRpcSerializer.Deserialize<RenderCapabilities>(renderResponseEnvelope7.Payload);
					if (allowTestingBackendCrash)
					{
						renderCapabilities.Operations.Add("TestingBackendCrash");
					}
					if (externalRpcAllowed())
					{
						renderCapabilities.Operations.Add("CreateAdditionalPipe");
					}
					renderCapabilities.Operations.Add("RegisterGuiProject");
					renderCapabilities.Operations.Add("ListExternalVideoSourceClients");
					renderCapabilities.Operations.Add("ManageExternalVideoSourceClient");
					if (_requests != null && externalRpcAllowed())
					{
						renderCapabilities.Operations.Add("GetExternalRpcRequest");
						renderCapabilities.Operations.Add("ResolveExternalRpcRequest");
						renderCapabilities.Operations.Add("ListExternalVideoSources");
						renderCapabilities.Operations.Add("ListExternalAudioSources");
						renderCapabilities.Operations.Add("ListExternalMaskSources");
						renderCapabilities.Operations.Add("ExternalMaskSourceProcess");
					}
					renderResponseEnvelope7.Payload = RenderRpcSerializer.Serialize(renderCapabilities);
				}
				return renderResponseEnvelope7;
			}
			if (request.ProtocolVersion < 2 || request.ProtocolVersion > 2)
			{
				return new RenderResponseEnvelope
				{
					RequestId = request.RequestId,
					Error = new RemoteError
					{
						Code = RenderErrorCode.ProtocolMismatch,
						Message = "Unsupported render protocol version."
					}
				};
			}
			RenderRpcSerializer.Deserialize<EmptyRequest>(request.Payload);
			string token2 = await CreatePipeAsync(ct).ConfigureAwait(continueOnCapturedContext: false);
			return new RenderResponseEnvelope
			{
				RequestId = request.RequestId,
				Payload = RenderRpcSerializer.Serialize(new CreateAdditionalPipeResponse
				{
					Token = token2
				})
			};
		}

		private async Task<string> CreatePipeAsync(CancellationToken ct, Guid guiSessionId = default(Guid), Guid externalClientId = default(Guid), string clientName = "", bool isolated = false, string[]? additionalSids = null, bool suppressConnectionNotification = false, string? token = null, bool renderService = false, Guid editingSessionId = default(Guid), int editingSessionRole = 0, bool allowUnauthorizedStaticIdPipe = false)
		{
			if (!allowUnauthorizedStaticIdPipe) ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed());
			if (additionalSids != null && additionalSids.Length > 0 && externalRequestPipeFactory == null)
			{
				throw new NotSupportedException("Additional RPC pipe SIDs are unavailable on this server.");
			}
			if (token == null)
			{
				token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
			}
			TaskCompletionSource taskCompletionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			using (_gate.EnterScope())
			{
				ObjectDisposedException.ThrowIf(_disposed, this);
				ct.ThrowIfCancellationRequested();
				_lifetime.Token.ThrowIfCancellationRequested();
				_listeners.Add(ListenAsync(token, taskCompletionSource, guiSessionId, externalClientId, clientName, isolated, additionalSids, suppressConnectionNotification, renderService, editingSessionId, editingSessionRole, allowUnauthorizedStaticIdPipe));
			}
			try
			{
				await taskCompletionSource.Task.ConfigureAwait(continueOnCapturedContext: false);
				if (!allowUnauthorizedStaticIdPipe) ExternalRpcPipeSettings.ThrowIfDisabled(externalRpcAllowed());
			}
			catch
			{
				RevokePipe(token);
				throw;
			}
			Logger.Log($"Created an additional render RPC pipe with {((additionalSids != null) ? additionalSids.Length : 0)} extra SIDs.");
			return token;
		}

		private void RevokePipe(string token)
		{
			if (_pipeLifetimes.TryGetValue(token, out CancellationTokenSource value))
			{
				try
				{
					value.Cancel();
				}
				catch (ObjectDisposedException)
				{
				}
			}
		}

		private async Task ListenAsync(string token, TaskCompletionSource ready, Guid guiSessionId, Guid externalClientId, string clientName, bool isolated, string[]? additionalSids, bool suppressConnectionNotification, bool renderService, Guid editingSessionId = default(Guid), int editingSessionRole = 0, bool allowUnauthorizedStaticIdPipe = false)
		{
			using CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, (guiSessionId == Guid.Empty) ? CancellationToken.None : _gui.GetLifetime(guiSessionId));
			_pipeLifetimes[token] = cancellationTokenSource;
			try
			{
				IRenderService inner = ((renderService || guiSessionId == Guid.Empty) ? service : _gui.Bind(guiSessionId, suppressConnectionNotification, token, editingSessionId, editingSessionRole));
				if (!string.IsNullOrWhiteSpace(clientName))
				{
					inner = new ExternalRpcMetadataPipeService(inner, clientName);
				}
				if (externalClientId != Guid.Empty)
				{
					inner = new ExternalVideoSourcePipeService(this, inner, externalClientId, clientName);
				}
				string text = ((renderService || guiSessionId != Guid.Empty) ? "-rendering_rpc" : string.Empty);
				Func<string, bool, NamedPipeServerStream>? pipeFactory = additionalPipeFactory;
				bool singleConnection = externalPipeSingleConnection?.Invoke() ?? true;
				Func<bool> rpcAllowed = externalRpcAllowed;
				if (allowUnauthorizedStaticIdPipe)
				{
					// No authorization, accepts any local user and stays reusable across connections.
					singleConnection = false;
					rpcAllowed = static () => true;
					if (unauthorizedStaticIdPipeFactory is { } staticIdPipeFactory) pipeFactory = (name, _) => staticIdPipeFactory(name);
				}
				await server.RunListenerAsync("projectFrameCut-rpc-" + token + text, token, inner, cancellationTokenSource.Token, ready, externalClientId, pipeFactory, isolated, singleConnection, rpcAllowed).ConfigureAwait(continueOnCapturedContext: false);
			}
			catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
			{
			}
			catch (Exception ex2)
			{
				Logger.Log("Additional render RPC listener stopped (" + ex2.GetType().Name + ").", "error");
			}
			finally
			{
				_pipeLifetimes.TryRemove(token, out CancellationTokenSource _);
			}
		}

		void IExternalRpcAuthorizationHost.SetAuthorizations(IReadOnlyList<ExternalRpcClientAuthorization> authorizations)
		{
			Dictionary<Guid, ExternalRpcClientAuthorization> value = authorizations.ToDictionary((ExternalRpcClientAuthorization item) => item.ClientId, (ExternalRpcClientAuthorization item) => item);
			Volatile.Write(ref _authorizations, value);
			_requests?.SetAuthorizations(authorizations);
		}

		private bool IsAuthorized(Guid clientId)
		{
			ExternalRpcClientAuthorization value;
			return externalRpcAllowed() && Volatile.Read(in _authorizations).TryGetValue(clientId, out value) && !value.Revoked;
		}

		private bool AreExternalSourcesAllowed(Guid clientId)
		{
			return IsAuthorized(clientId) && externalSourcesAllowed();
		}

		public async ValueTask DisposeAsync()
		{
			Task[] tasks;
			using (_gate.EnterScope())
			{
				if (_disposed)
				{
					return;
				}
				_disposed = true;
				tasks = _listeners.ToArray();
			}
			_gui.Dispose();
			_lifetime.Cancel();
			if (_requests != null)
			{
				await _requests.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false);
			}
			await Task.WhenAll(tasks).ConfigureAwait(continueOnCapturedContext: false);
			_lifetime.Dispose();
			Logger.Log("Closed additional render RPC pipes.");
		}
	}

	private readonly IRenderService _service = service ?? throw new ArgumentNullException("service");

	private readonly Func<bool> _externalRpcAllowed = externalRpcAllowed ?? ((Func<bool>)(() => requestDirectory == null || ExternalRpcPipeSettings.Load(Path.GetDirectoryName(Path.GetFullPath(requestDirectory))).AllowExternalRPC));

	private readonly Func<bool> _externalSourcesAllowed = externalSourcesAllowed ?? ((Func<bool>)(() => requestDirectory == null || ExternalSourceSettings.Load(Path.GetDirectoryName(Path.GetFullPath(requestDirectory))).AllowRpcSources));

	public bool AllowTestingBackendCrash { get; init; }

	public async Task RunAsync(string pipeName, string token, string? expectedParentPid = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		if (string.IsNullOrWhiteSpace(pipeName))
		{
			throw new ArgumentException("Pipe name is required.", "pipeName");
		}
		if (string.IsNullOrWhiteSpace(token))
		{
			throw new ArgumentException("Pipe token is required.", "token");
		}
		using CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		Task task = NamedPipeRpcServer.StartParentMonitor(expectedParentPid, cancellationTokenSource);
		await using AdditionalPipeHost additionalPipeHost = (allowAdditionalPipes ? new AdditionalPipeHost(this, _service, cancellationTokenSource.Token, requestDirectory, additionalPipeFactory, externalPipeSingleConnection, _externalRpcAllowed, _externalSourcesAllowed, AllowTestingBackendCrash, externalRequestPipeFactory, unauthorizedStaticIdPipeFactory) : null);
		try
		{
			IRenderService renderService = additionalPipeHost;
			await RunListenerAsync(pipeName, token, renderService ?? _service, cancellationTokenSource.Token).ConfigureAwait(continueOnCapturedContext: false);
		}
		finally
		{
			cancellationTokenSource.Cancel();
			try
			{
				await task.ConfigureAwait(continueOnCapturedContext: false);
			}
			catch
			{
			}
		}
	}

	public async Task RunExternalAsync(string token, string? expectedParentPid = null, CancellationToken cancellationToken = default(CancellationToken))
	{
		ExternalRpcPipeSettings.ThrowIfDisabled(_externalRpcAllowed());
		if (string.IsNullOrEmpty(token) || token.Length != 64 || !token.All(Uri.IsHexDigit))
		{
			throw new ArgumentException("External RPC token must contain exactly 64 hexadecimal characters.", "token");
		}
		using CancellationTokenSource cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		Task task = NamedPipeRpcServer.StartParentMonitor(expectedParentPid, cancellationTokenSource);
		List<Task> list = new List<Task>();
		try
		{
			Func<bool>? func = externalPipeSingleConnection;
			if (func != null && func())
			{
				string pipeName = "projectFrameCut-rpc-" + token;
				IRenderService service = _service;
				CancellationToken token2 = cancellationTokenSource.Token;
				Func<string, bool, NamedPipeServerStream> pipeFactory = additionalPipeFactory;
				Func<bool> externalRpcAllowed = _externalRpcAllowed;
				await RunListenerAsync(pipeName, token, service, token2, null, default(Guid), pipeFactory, isolated: false, singleConnection: true, externalRpcAllowed).ConfigureAwait(continueOnCapturedContext: false);
				return;
			}
			while (true)
			{
				cancellationTokenSource.Token.ThrowIfCancellationRequested();
				ExternalRpcPipeSettings.ThrowIfDisabled(_externalRpcAllowed());
				string text = "projectFrameCut-rpc-" + token;
				NamedPipeServerStream namedPipeServerStream = ((additionalPipeFactory == null) ? new NamedPipeServerStream(text, PipeDirection.InOut, -1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous) : additionalPipeFactory(text, arg2: false));
			try 			{ 				await namedPipeServerStream.WaitForConnectionAsync(cancellationTokenSource.Token).ConfigureAwait(continueOnCapturedContext: false); 			} 			catch 			{ 				await namedPipeServerStream.DisposeAsync().ConfigureAwait(continueOnCapturedContext: false); 				throw; 			}
				IRenderService service2 = _service;
				CancellationToken token3 = cancellationTokenSource.Token;
				Func<bool> externalRpcAllowed = _externalRpcAllowed;
				list.Add(HandleConnectionAsync(namedPipeServerStream, token, service2, token3, default(Guid), externalRpcAllowed));
				for (int num2 = list.Count - 1; num2 >= 0; num2--)
				{
					if (list[num2].IsCompleted)
					{
						await list[num2].ConfigureAwait(continueOnCapturedContext: false);
						list.RemoveAt(num2);
					}
				}
			}
		}
		finally
		{
			cancellationTokenSource.Cancel();
			try
			{
				await Task.WhenAll(list).ConfigureAwait(continueOnCapturedContext: false);
			}
			finally
			{
				await task.ConfigureAwait(continueOnCapturedContext: false);
			}
		}
	}
}
