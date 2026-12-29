using Microsoft.Maui.Controls;
using projectFrameCut.Setting.SettingPages;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;

using projectFrameCut.Render.RenderAPIBase.Sources;
using projectFrameCut.Render.Compose;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.RenderAPIBase.ClipAndTrack;
using projectFrameCut.Drawing.Vector.ImportExport;
using projectFrameCut.Drawing.Text.Typology;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Effect;
using projectFrameCut.InteractableEditor;
using projectFrameCut.LivePreview;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Services;
using projectFrameCut.Shared;

using static projectFrameCut.Setting.SettingManager.SettingsManager;
using projectFrameCut.ApplicationAPIBase.Views.MarkdownToXAML;
using projectFrameCut.Render.HwAccelEngine.VectorRasterizer;
using System.ComponentModel;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Editing;
using CommunityToolkit.Maui.Extensions;

namespace projectFrameCut
{
    public partial class MainSettingsPage : ContentPage
    {
        public static Page instance;

        public MainSettingsPage()
        {
            InitializeComponent();     
            RemoteSourcesSettingButton.IsVisible = MauiProgram.ShowRemoteSources;

            instance = this;
            HintLabel.Text = SettingLocalizedResources.General_SelectAPageToGo;
            string channelStr = "";
#if WINDOWS
            channelStr = $" ({Helper.HelperProgram.AppChannel} channel)";
#endif
            VersionLabel.Text = $"{Localized.AppBrand} v{Assembly.GetExecutingAssembly()?.GetName()?.Version?.ToString() ?? "Unknown"}{channelStr}";
            CopyrightText.Text += DateTime.Now.Year.ToString();
        }

        private async void OnGeneralSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new GeneralSettingPage());
        }
        private async void OnEditSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new EditSettingPage());
        }
        private async void OnUserDataSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new UserDataManagePage());
        }
        private async void OnSecuritySettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new SecuritySettingPage());
        }
        private async void OnRenderSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new RenderSettingPage());
        }
        private async void OnRenderDiagnosticClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new RenderDiagnosticPage());
        }
        private async void OnMiscSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new MiscSettingPage());
        }
        private async void OnExtensibilitySettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new ExtensibilitySettingPage());
        }
        private async void OnRemoteSourcesSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new RemoteSourcesSettingPage());
        }
        private async void OnAboutSettingClicked(object sender, EventArgs e)
        {
            await NavigateAsync(new AboutSettingPage());
        }

        private async void AdvancedSettingButton_Clicked(object sender, EventArgs e)
        {
            await NavigateAsync(new AdvancedSettingPage());
        }

        private async void TestPageButton_Clicked(object sender, EventArgs e)
        {
            await NavigateAsync(new TestPage());
        }

        private Task NavigateAsync(Page page)
        {
            try
            {
                return Navigation.PushAsync(page);
            }
            catch (Exception ex)
            {
                Log(ex, $"Navigate to {page.GetType().Name}", this);
                var errpage = new ContentPage
                {
                    Content = new Label
                    {
                        Text = Localized.AppShell_NavFailed(ex, page.GetType().Name),
                        HorizontalOptions = LayoutOptions.Center,
                        VerticalOptions = LayoutOptions.Center
                    }
                };
                return Navigation.PushAsync(errpage);
            }
        }

        protected override void OnAppearing()
        {
            base.OnAppearing();
            SyncSettingToModules();
            RenderDiagnosticButton.IsVisible = IsBoolSettingTrue("render_DumpDiagData");
            if (IsBoolSettingTrue("DeveloperMode"))
            {
                TestPageButton.IsVisible = true;
                AdvancedSettingButton.IsVisible = true;
            }
        }

        public static async Task RebootApp(Page currentPage)
        {
            var conf = await currentPage.DisplayAlertAsync(Localized._Info,
                                        SettingLocalizedResources.CommonStr_RebootRequired(),
                                        Localized._Confirm,
                                        Localized._Cancel);
            if (conf)
            {
                await FlushAndStopAsync();
                await currentPage.ShowPopupAsync(new VerticalStackLayout
                {
                    HorizontalOptions = LayoutOptions.Center,
                    VerticalOptions = LayoutOptions.Center,
                    Children =
                    {
                        new ActivityIndicator { IsRunning = true },
                        new Label { Text = Localized.LandingPage_Loading }
                    }
                });
                try
                {
                    var timeoutCT = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await LocalDaemonHost.ShutdownAsync(timeoutCT.Token);
                }
                catch { }
                if (Debugger.IsAttached) //let user to reboot in debugger
                {
                    Debugger.Break();
                    Environment.Exit(0);
                }
#if WINDOWS
                WinUI.Program.RebootApp();
#endif  
                Environment.Exit(0);

            }
        }

        [Description("ApplySecuritySettings")]
        public static void SyncSettingToModules()
        {
            try
            {
                if (!IsSettingExists("UserName") || string.IsNullOrWhiteSpace(GetSetting("UserName", "")))
                {
                    try
                    {
                        var rnd = new RandomNameGenerator(Localized.RandomNameGenerator_Adjectives.Replace("，", ",").Split(',').Select(c => c.TrimStart(' ').TrimEnd(' ').Trim()), Localized.RandomNameGenerator_Nouns.Replace("，", ",").Split(',').Select(c => c.TrimStart(' ').TrimEnd(' ').Trim()), (a, b) => Localized.RandomNameGenerator_Contacter(a, b));
                        WriteSetting("UserName", rnd.Generate());
                    }
                    catch
                    {
                        WriteSetting("UserName", OperatingSystem.IsWindows() ? Environment.UserName : "default user");

                    }
                }


                if (IsBoolSettingTrue("render_SaveCheckpoint"))
                {
                    try { Directory.CreateDirectory(Path.Combine(MauiProgram.DataPath, "RenderCheckpoint")); }
                    catch { /* iOS sandbox fallback */ }
                    MyLoggerExtensions.SaveDiagResult = true;
                    MyLoggerExtensions.DiagResultPath = Path.Combine(MauiProgram.DataPath, "RenderCheckpoint");

                }
                else
                {
                    MyLoggerExtensions.SaveDiagResult = false;
                }
                if (IsBoolSettingTrueOrDefault("render_forceImpType_ForceHwAccel", true))
                {
                    EffectHelper.ForcePreferToType = EffectImplementType.HwAcceleration;
                }
                else if (IsBoolSettingTrue("render_forceImpType_ForceIPicture"))
                {
                    EffectHelper.ForcePreferToType = EffectImplementType.IPicture;
                }
                else
                {
                    EffectHelper.ForcePreferToType = null;
                }

                if (IsBoolSettingTrue("diag_TraceIPictureObject"))
                {
                    PictureLifecycleTracker.Enabled = true;
                    PictureLifecycleTracker.TrackCollection = true;
                    PictureLifecycleTracker.FireEventOnDispose = true;
                    PictureLifecycleTracker.PictureDisposed += (s, e) =>
                    {
                        Log($"""
                        A {e.Picture.GetType().Name} Picture disposed.
                        Picture info: {e.Picture.Width}x{e.Picture.Height}, bpp: {e.Picture.BitPerPixel}, CanBeDisposed: {e.Picture.CanBeDisposed}
                        Create at {e.LifecycleState.CreatedAtUtc}, Disposed at {e.LifecycleState.DisposedAtUtc} (survived {e.LifecycleState.LifetimeToDispose})

                        Dispose stack:
                        {e.LifecycleState.DisposeStack}

                        Process Stack:
                        {PictureProcessStack.FormatProcessStackForLog(e.Picture.ProcessStack)}
                        """);
                    };
                }
                else
                {
                    PictureLifecycleTracker.Enabled = false;
                    PictureLifecycleTracker.TrackCollection = false;
                    PictureLifecycleTracker.FireEventOnDispose = false;
                }
                IPicture.AllowPixelModeDowngrade = !IsBoolSettingTrue("render_DisallowPictureModeDowngrade");

                ClassicOverlayMixture.EnableApproximatePath = IsBoolSettingTrue("render_preferApproximateMixture");
                HwAccelPictureSession.DefaultEnableBufferPoolLimit = RenderSchedulingSettings.EnableGpuBufferPoolLimit;
                HwAccelPictureSession.DefaultBufferPoolMaxBytes = RenderSchedulingSettings.GpuBufferPoolMaxBytes;
                IVectorContentClip.GlobalDefaultAntiAliasMode = GetSetting("render_preferredAntiAliasMode", "ssaa4x") switch { "ssaa8x" => AntiAliasMode.SSAA8x, "ssaa4x" => AntiAliasMode.SSAA4x, "ssaa2x" => AntiAliasMode.SSAA2x, _ => AntiAliasMode.None };
                IVectorContentClip.GlobalDefaultRasterizer = IsBoolSettingTrueOrDefault("render_enableHwAccelRasterizer", true) ? new VectorToPictureHwAccel() : new projectFrameCut.Render.RenderAPIBase.VectorContent.CpuVectorPictureRasterizer();
                NormalTypesettingEngine.DebugDumpAdvance = Debugger.IsAttached && IsBoolSettingTrue("diag_TypesettingEngineDiagMode");
                TextClip.DiagMode = IsBoolSettingTrue("diag_TypesettingEngineDiagMode");
                IntArithmeticValueProviderEffect.ReturnZeroWhenDividedByZero = IsBoolSettingTrue("diag_ReturnZeroWhenDividedByZeroInIntArithmeticNode");

                ProjectOpenLock.EnabledProjectLocking = !IsBoolSettingTrueOrDefault("Edit_DisableProjectLocking", false);

                DynamicPreview.DefaultOutputMode = ParsePreviewOutputMode(GetSetting("Edit_PreviewOutputMode", nameof(NativePreviewOutputMode.Required)));
                DynamicPreview.IgnorePreviewWindowSize = IsBoolSettingTrue("Edit_IgnorePreviewWindowSize");
                DynamicPreview.TargetResolutionPixels = Math.Max(0, GetSettingAs<long>(DynamicPreviewSettings.TargetPixelsSettingKey, 0, 0));
                LivePreviewer.DefaultOutputMode = DynamicPreview.DefaultOutputMode;
                IColorAdjustEffect.AllowColorAdjustAppearInEffectEditor = IsBoolSettingTrue("Edit_AllowColorAdjustAppearInEffectEditor");

                Markdown2XAML.ApplySecuritySettings(
                    enableRendering: IsBoolSettingTrueOrDefault("Security_RichText_EnableRendering", true),
                    enableDisplayingImage: IsBoolSettingTrueOrDefault("Security_RichText_EnableDisplayingImage", true),
                    enableDisplayingHtml: IsBoolSettingTrueOrDefault("Security_RichText_EnableDisplayingHtml", true),
                    enableDisplayingXAML: IsBoolSettingTrueOrDefault("Security_RichText_EnableDisplayingXAML", true),
                    enableXAMLExternalSource: IsBoolSettingTrueOrDefault("Security_RichText_EnableXAMLExternalSource", false)
                );

                HttpDecoderContext.Enabled = IsBoolSettingTrueOrDefault("Security_RemoteContent_EnableHttpDecoder", true);

            }
            catch (Exception ex)
            {
                Log(ex, "Setup modules");
            }

            static NativePreviewOutputMode ParsePreviewOutputMode(string value)
                => Enum.TryParse<NativePreviewOutputMode>(value, ignoreCase: true, out var mode) && mode == NativePreviewOutputMode.Disabled
                    ? NativePreviewOutputMode.Disabled
                    : NativePreviewOutputMode.Required;

        }
        int count = 0;
        private async void TapGestureRecognizer_Tapped(object sender, TappedEventArgs e)
        {
            count++;
            if (MauiProgram.IsStoreMode)
            {
                if (count >= 20)
                {
                    var response = await DisplayPromptAsync(Localized._Info, "");
                    if (!string.IsNullOrWhiteSpace(response)) WriteSetting("StoreModeOverride", response);
                }
            }
            else
            {
                if (count >= 20)
                {
                    if (!IsBoolSettingTrue("DeveloperMode"))
                    {
                        WriteSetting("DeveloperMode", "True");
                        await DisplayAlertAsync(Localized._Info, "🛠️✅", Localized._OK);
                    }
                }
            }

        }


    }
}
