#if WINDOWS
using System.Text.Json;
using projectFrameCut.ApplicationAPIBase.Project;
using projectFrameCut.Asset;
using projectFrameCut.DraftStuff;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using projectFrameCut.Shared.Text;
using Whisper.net;
using Whisper.net.Wave;
using projectFrameCut.Controls;

namespace projectFrameCut;

public partial class DraftPage
{
    private SubtitleRecognitionPage? _subtitleRecognitionPage;

    internal async Task<bool> OpenSubtitleRecognitionAsync()
    {
        if (IsReadonly || IsRemoteProject || AlreadyDisappeared || IsClipMoving || IsGuiBatchOverlayVisible ||
            _pendingClipPlacementFactory is not null || _subtitleRecognitionPage is not null)
            return false;

        var page = new SubtitleRecognitionPage(this);
        var window = Window;
        var titleBar = window?.TitleBar;
        _subtitleRecognitionPage = page;
        try
        {
            if (window is not null) window.TitleBar = null;
            await Navigation.PushModalAsync(page, false);
            return await page.Completion;
        }
        catch (Exception ex)
        {
            Log(ex, "Open subtitle recognition", this);
            return false;
        }
        finally
        {
            if (window is not null && window.TitleBar is null) window.TitleBar = titleBar;
            _subtitleRecognitionPage = null;
        }
    }

    private async Task<string?> RecognizeSubtitlesAsync(string model, string language, Action<string> setStatus,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        setStatus(Localized.RenderPage_SubProg_ComposeAudio);
        var stageError = Localized.Subtitle_AsrMixFailed;
        var sessionId = Guid.NewGuid();
        IRenderClient? client = null;
        SubtitleData data;
        bool draftChanged = false;
        void TimelineChanged(object? sender, ClipUpdateEventArgs args)
        {
            draftChanged = true;
            cancellation.Cancel();
        }

        try
        {
            var draft = DraftImportAndExportHelper.ExportFromDraftPage(this, includeUiOnlyClips: false, rebuildEffects: false);
            uint duration = Math.Max(draft.Duration, draft.AudioDuration);
            if (duration == 0) return Localized.Subtitle_AsrNoAudio;
            await RefreshRemoteAssetsAsync(draft, token);
            var request = new OpenProjectRequest
            {
                SessionId = sessionId,
                DisableProjectPlugins = !LoadProjectPlugins,
                ProjectRoot = WorkingPath,
                CacheRoot = ProjectCachePaths.GetRoot(WorkingPath),
                AllowedExternalSources = ProjectExternalSourceService.GetApprovals(WorkingPath),
                ProjectJson = JsonSerializer.Serialize(ProjectInfo, DraftJSONOption),
                TimelineJson = JsonSerializer.Serialize(draft, DraftJSONOption),
                ProjectWidth = Math.Max(1, ProjectInfo.RelativeWidth),
                ProjectHeight = Math.Max(1, ProjectInfo.RelativeHeight),
                FrameRate = Math.Max(1, (int)ProjectInfo.TargetFrameRate),
                Assets = Assets.Concat(GlobalAssetSnapshot.Where(a => !Assets.ContainsKey(a.Key)))
                    .Where(a => !string.IsNullOrWhiteSpace(a.Value.Path))
                    .Select(a => new AssetPathEntry { AssetId = a.Key, Path = a.Value.Path! }).ToList()
            };
            OnClipChanged += TimelineChanged;
#if ANDROID
            await Task.Run(() => RenderRpcBootstrap.Initialize(WorkingPath, projectName: ProjectInfo.ProjectName,
                cancellationToken: token, useEditing: ProjectEditing is not null), token);
#else
            RenderRpcBootstrap.Initialize(WorkingPath, projectName: ProjectInfo.ProjectName, cancellationToken: token, useEditing: ProjectEditing is not null);
#endif
            client = RenderRpcBootstrap.Client;
            await client.OpenProjectAsync(request, token);
            var artifact = await client.RenderAudioSegmentAsync(new AudioSegmentRequest
            {
                SessionId = sessionId, Length = duration, FrameRate = request.FrameRate,
                SampleRate = 16000, Channels = 2, Temporary = true
            }, token);
            var audioPath = RenderRpcBootstrap.ResolveArtifactPath(WorkingPath, artifact);

            stageError = Localized.Subtitle_AsrModelFailed;
            setStatus(Localized.Subtitle_AsrRecognizing);
            data = await Task.Run(async () =>
            {
                if (language != "auto" && !WhisperFactory.GetSupportedLanguages().Contains(language))
                    throw new ArgumentException(Localized.Subtitle_AsrLanguage);
                using var factory = WhisperFactory.FromPath(model, new WhisperFactoryOptions { UseGpu = false });
                using var processor = factory.CreateBuilder().WithLanguage(language).Build();
                stageError = Localized.Subtitle_AsrRecognitionFailed;
                using var audio = File.OpenRead(audioPath);
                var samples = await new WaveParser(audio).GetAvgSamplesAsync(token);
                if (!Array.Exists(samples, sample => sample != 0f)) return new SubtitleData();
                long end = duration * 1000L / request.FrameRate;
                var cues = new List<SubtitleCue>();
                await foreach (var segment in processor.ProcessAsync(samples, token))
                {
                    var text = segment.Text.Trim();
                    long startMs = Math.Clamp((long)segment.Start.TotalMilliseconds, 0, end);
                    long endMs = Math.Clamp((long)segment.End.TotalMilliseconds, 0, end);
                    if (text.Length > 0 && startMs < endMs)
                        cues.Add(new() { StartMilliseconds = startMs, EndMilliseconds = endMs, Markdown = MarkdownText.Escape(text) });
                }

                var ordered = cues.OrderBy(c => c.StartMilliseconds).ThenBy(c => c.EndMilliseconds).ToArray();
                for (int i = 0; i + 1 < ordered.Length; i++)
                    ordered[i].EndMilliseconds = Math.Min(ordered[i].EndMilliseconds, ordered[i + 1].StartMilliseconds);
                return new SubtitleData { Cues = ordered.Where(c => c.StartMilliseconds < c.EndMilliseconds).ToList() };
            }, token);
        }
        catch (OperationCanceledException)
        {
            return draftChanged ? Localized.Subtitle_AsrDraftChanged : Localized._Cancel;
        }
        catch (RenderRpcException ex) when (ex.Error.Message == "The project does not contain audio sources.")
        {
            return Localized.Subtitle_AsrNoAudio;
        }
        catch (Exception ex)
        {
            Log(ex, "Generate subtitles", this);
            return token.IsCancellationRequested
                ? (draftChanged ? Localized.Subtitle_AsrDraftChanged : Localized._Cancel)
                : $"{stageError}{Environment.NewLine}{ex.Message}";
        }
        finally
        {
            if (client is not null)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await client.CloseProjectAsync(sessionId, timeout.Token);
                }
                catch (Exception ex) { Log(ex, "Close subtitle recognition render session", this); }
            }
            OnClipChanged -= TimelineChanged;
        }

        if (draftChanged) return Localized.Subtitle_AsrDraftChanged;
        if (token.IsCancellationRequested || IsReadonly || AlreadyDisappeared) return Localized._Cancel;
        if (data.Cues.Count == 0) return Localized.Subtitle_AsrNoSpeech;
        try
        {
            AddRecognizedSubtitles(data);
            return null;
        }
        catch (Exception ex)
        {
            Log(ex, "Add recognized subtitles", this);
            return Localized._ExceptionTemplate(ex);
        }
    }

    private void AddRecognizedSubtitles(SubtitleData data)
    {
        string name = Localized.Subtitle_AsrGenerate;
        uint duration = SubtitleData.FrameAt(data.Cues[^1].EndMilliseconds, ProjectInfo.TargetFrameRate);
        data.Style.FontSize = Math.Max(12, ProjectInfo.RelativeHeight * 48f / 1080);
        data.Style.StrokeThickness = Math.Max(1, ProjectInfo.RelativeHeight * 2f / 1080);
        data.BottomMargin = Math.Max(12, ProjectInfo.RelativeHeight * 60f / 1080);
        data.Validate();
        int track = Tracks.Keys.Where(k => k >= SubTrackOffset).DefaultIfEmpty(SubTrackOffset - 1).Max() + 1;
        var clip = ClipElementUI.CreateClip(0, FrameToPixel(duration), track, labelText: name,
            background: new SolidColorBrush(Colors.SlateGray));
        clip.ClipType = ClipMode.SubtitleClip;
        clip.FromPlugin = InternalPluginBase.InternalPluginBaseID;
        clip.isInfiniteLength = true;
        clip.sourceSecondPerFrame = 1f / ProjectInfo.TargetFrameRate;
        clip.TargetWidth = ProjectInfo.RelativeWidth;
        clip.TargetHeight = ProjectInfo.RelativeHeight;
        clip.ExtraData[SubtitleData.MetadataKey] = data;
        AddATrack(track);
        RegisterClip(clip, resolveOverlap: false);
        AddAClip(clip);
        OnClipChanged?.Invoke(this, new ClipUpdateEventArgs
        {
            Reason = ClipUpdateReason.ClipAdded,
            SourceId = clip.Id,
            SourceName = name,
            DetailInfo = ClipUpdateEventArgs.BuildChangeReason(ClipUpdateReason.ClipAdded, name)
        });
    }

    private sealed class SubtitleRecognitionPage : DimmedModalPage
    {
        private readonly DraftPage _owner;
        private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Label _modelName = new() { LineBreakMode = LineBreakMode.MiddleTruncation };
        private readonly Label _status = new();
        private readonly Entry _language = new() { Placeholder = Localized.Subtitle_AsrLanguage };
        private readonly ActivityIndicator _busy = new();
        private readonly Button _pick = new() { Text = Localized.Subtitle_AsrSelectModel };
        private readonly Button _generate = new() { Text = Localized.Subtitle_AsrGenerate, IsEnabled = false };
        private readonly Button _cancel = new() { Text = Localized._Cancel };
        private CancellationTokenSource? _cancellation;
        private string? _model;
        private bool _created;
        private bool _dismissed;

        public Task<bool> Completion => _completion.Task;

        public SubtitleRecognitionPage(DraftPage owner)
        {
            _owner = owner;
            Title = Localized.Subtitle_AsrGenerate;
            _pick.Clicked += PickModel;
            _generate.Clicked += Generate;
            _cancel.Clicked += async (_, _) => await CancelOrCloseAsync();
            Content = new ScrollView
            {
                Content = CreateModalPanel(new VerticalStackLayout
                {
                    Spacing = 12,
                    Children =
                    {
                        new Label { Text = Title, FontSize = 24 },
                        _pick, _modelName, _language, _status, _busy,
                        new HorizontalStackLayout { Spacing = 8, Children = { _generate, _cancel } }
                    }
                }, 520)
            };
        }

        private async void PickModel(object? sender, EventArgs args)
        {
            _pick.IsEnabled = false;
            _generate.IsEnabled = false;
            try
            {
                var file = await FilePicker.Default.PickAsync(new PickOptions
                {
                    PickerTitle = Localized.Subtitle_AsrSelectModel,
                    FileTypes = new FilePickerFileType(new Dictionary<DevicePlatform, IEnumerable<string>>
                    {
                        [DevicePlatform.WinUI] = [".bin"]
                    })
                });
                if (file is null) return;
                _model = file.FullPath;
                _modelName.Text = file.FileName;
                _status.Text = "";
            }
            catch (Exception ex)
            {
                Log(ex, "Select subtitle recognition model", _owner);
                _status.Text = ex.Message;
            }
            finally
            {
                _pick.IsEnabled = true;
                _generate.IsEnabled = _model is not null;
            }
        }

        private async void Generate(object? sender, EventArgs args)
        {
            if (_model is null || _cancellation is not null) return;
            using var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            _pick.IsEnabled = _language.IsEnabled = _generate.IsEnabled = false;
            _busy.IsRunning = true;
            try
            {
                var language = _language.Text?.Trim().ToLowerInvariant();
                var error = await _owner.RecognizeSubtitlesAsync(_model, string.IsNullOrEmpty(language) ? "auto" : language,
                    status => _status.Text = status, cancellation);
                _created = error is null;
                if (_created || error == Localized._Cancel)
                    await CloseAsync();
                else _status.Text = error;
            }
            finally
            {
                _cancellation = null;
                _busy.IsRunning = false;
                _pick.IsEnabled = _language.IsEnabled = _generate.IsEnabled = !_created;
                _cancel.IsEnabled = true;
                if (_dismissed) _completion.TrySetResult(_created);
            }
        }

        private Task CancelOrCloseAsync()
        {
            if (_cancellation is null) return CloseAsync();
            _cancel.IsEnabled = false;
            CancelRecognition();
            return Task.CompletedTask;
        }

        private async Task CloseAsync()
        {
            if (Navigation.ModalStack.LastOrDefault() != this) return;
            try { await Navigation.PopModalAsync(false); }
            catch (Exception ex) { Log(ex, "Close subtitle recognition", _owner); }
        }

        public void CancelRecognition() => _cancellation?.Cancel();

        protected override bool OnBackButtonPressed()
        {
            _ = CancelOrCloseAsync();
            return true;
        }

        protected override void OnDisappearing()
        {
            _dismissed = true;
            CancelRecognition();
            if (_cancellation is null) _completion.TrySetResult(_created);
            base.OnDisappearing();
        }
    }
}
#endif
