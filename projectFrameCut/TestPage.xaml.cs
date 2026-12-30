using CommunityToolkit.Maui;
using CommunityToolkit.Maui.Extensions;
using FFmpeg.AutoGen;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Devices;
using projectFrameCut.ApplicationAPIBase.Helpers;
using projectFrameCut.ApplicationAPIBase.Interaction;
using projectFrameCut.ApplicationAPIBase.Views.MultiWindowView;
using projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders;
using projectFrameCut.Controls;
using projectFrameCut.DraftStuff;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Drawing.Processing.Converting;
using projectFrameCut.Drawing.Text.Entry;
using projectFrameCut.Drawing.Text.FontHelper;
using projectFrameCut.Drawing.Vector;
using projectFrameCut.IntegratedAPIServer;
using projectFrameCut.Render.Benchmark;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.Compose;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.HwAccelEngine;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Services;
using projectFrameCut.Shared;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Tasks;
using Color = Microsoft.Maui.Graphics.Color;
using DatePicker = Microsoft.Maui.Controls.DatePicker;
using Path = System.IO.Path;
using Rectangle = Microsoft.Maui.Controls.Shapes.Rectangle;
using projectFrameCut.ApplicationAPIBase.Views.MarkdownToXAML;
using projectFrameCut.Render.ClipsAndTracks.Text;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;



#if ANDROID
using projectFrameCut.Platforms.Android;
using projectFrameCut.Render.HwAccelEngine.Platforms.Android;

#endif

#if WINDOWS

#endif

namespace projectFrameCut;

public partial class TestPage : ContentPage
{
    private IntegratedApiServer? networkTestServer;
    private CancellationTokenSource? _interactableBenchmarkCancellation;
    private static readonly ImageSource BenchmarkPreviewImageSource = ImageSource.FromFile("dotnet_bot.png");

    public TestPage()
    {
        InitializeComponent();

        ((IInteractableEditor)BenchmarkInteractableEditor).SetVideoSize(1920, 1080);
        BenchmarkLightweightInteractableEditor.SetVideoSize(1920, 1080);
        BenchmarkNativeLightweightInteractableEditor.SetVideoSize(1920, 1080);

        Loaded += TestPage_Loaded;

        TaskbarOptionPicker.ItemsSource = Enum.GetValues<TaskbarVisibilityMode>().Select(c => c.ToString()).ToList();

#if WINDOWS
        MultiWindowItem.ContextMenuProviderGetter = new(() => new WindowsContextMenuBuilder());
#endif
#if WINDOWS || LINUX
        // AcceleratorsManager was initialized during plugin load.
        if (projectFrameCut.Render.HwAccelEngine.AcceleratorsManager.DefaultAccelerator is null)
        {
            Log("WARNING: No ILGPU accelerator found on this device. GPU-accelerated operations will fall back to software.");
        }
#endif
    }

    private enum InteractableBenchmarkTarget
    {
        Full,
        Lightweight,
        NativeLightweight
    }

    private async void BenchmarkFullEditorButton_Clicked(object? sender, EventArgs e)
        => await RunInteractableBenchmarkAsync(InteractableBenchmarkTarget.Full);

    private async void BenchmarkLightweightEditorButton_Clicked(object? sender, EventArgs e)
        => await RunInteractableBenchmarkAsync(InteractableBenchmarkTarget.Lightweight);

    private async void BenchmarkNativeLightweightEditorButton_Clicked(object? sender, EventArgs e)
        => await RunInteractableBenchmarkAsync(InteractableBenchmarkTarget.NativeLightweight);

    private async Task RunInteractableBenchmarkAsync(InteractableBenchmarkTarget target)
    {
        if (_interactableBenchmarkCancellation is { } running)
        {
            running.Cancel();
            return;
        }

        if (!int.TryParse(InteractableBenchmarkCountEntry.Text, out var elementCount) || elementCount is < 1 or > 5000)
        {
            InteractableBenchmarkResultLabel.Text = "Enter an element count from 1 to 5000.";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _interactableBenchmarkCancellation = cancellation;
        var (startButton, editor, editorName) = target switch
        {
            InteractableBenchmarkTarget.Full => (
                BenchmarkFullEditorButton,
                (IInteractableEditor)BenchmarkInteractableEditor,
                "InteractableEditor"),
            InteractableBenchmarkTarget.Lightweight => (
                BenchmarkLightweightEditorButton,
                (IInteractableEditor)BenchmarkLightweightInteractableEditor,
                "LightweightInteractableEditor"),
            InteractableBenchmarkTarget.NativeLightweight => (
                BenchmarkNativeLightweightEditorButton,
                (IInteractableEditor)BenchmarkNativeLightweightInteractableEditor,
                "NativeLightweightInteractableEditor"),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
        };
        var allButtons = new[]
        {
            BenchmarkFullEditorButton,
            BenchmarkLightweightEditorButton,
            BenchmarkNativeLightweightEditorButton
        };
        startButton.Text = $"Stop {editorName}";
        foreach (var button in allButtons)
        {
            if (button != startButton)
            {
                button.IsEnabled = false;
            }
        }
        InteractableBenchmarkCountEntry.IsEnabled = false;

        var elements = Enumerable.Range(0, elementCount)
            .Select(index => new BenchmarkInteractableElement(index, 42))
            .ToList();
        var elapsed = Stopwatch.StartNew();
        var updates = 0;
        var latencyTotal = 0d;
        var latencyMax = 0d;
        var cycleTotal = 0d;
        var cycleMax = 0d;
        var previousCycleStart = 0d;
        var nextReport = TimeSpan.FromSeconds(1);

        try
        {
            while (elapsed.Elapsed < TimeSpan.FromSeconds(30) && !cancellation.IsCancellationRequested)
            {
                var cycleStart = elapsed.Elapsed.TotalMilliseconds;
                if (updates > 0)
                {
                    var cycle = cycleStart - previousCycleStart;
                    cycleTotal += cycle;
                    cycleMax = Math.Max(cycleMax, cycle);
                }

                for (var index = 0; index < elements.Count; index++)
                {
                    var element = elements[index];
                    element.DisplayName = $"Element {index + 1} - {updates}";
                    var width = element.Generator.Next(120, 961);
                    var height = element.Generator.Next(68, 541);
                    element.LogicalRect = new InteractiveRect(
                        element.Generator.Next(0, 1920 - width + 1),
                        element.Generator.Next(0, 1080 - height + 1),
                        width,
                        height);
                    element.Rotation = element.Generator.Next(-180, 181);
                }

                var updateStart = Stopwatch.GetTimestamp();
                editor.SetInteractiveElements(elements);
                editor.SetCurrentFrame((uint)updates);
                await editor.ApplyPreparedPreviewsAsync(CreateBenchmarkPreviews(elements));
                var latency = Stopwatch.GetElapsedTime(updateStart).TotalMilliseconds;
                latencyTotal += latency;
                latencyMax = Math.Max(latencyMax, latency);

                updates++;
                previousCycleStart = cycleStart;

                if (elapsed.Elapsed >= nextReport)
                {
                    InteractableBenchmarkResultLabel.Text = FormatInteractableBenchmarkResult(
                        editorName, elapsed, updates, latencyTotal, latencyMax, cycleTotal, cycleMax);
                    nextReport += TimeSpan.FromSeconds(1);
                }

                await Task.Delay(16);
            }

            InteractableBenchmarkResultLabel.Text = FormatInteractableBenchmarkResult(
                editorName, elapsed, updates, latencyTotal, latencyMax, cycleTotal, cycleMax);
        }
        finally
        {
            _interactableBenchmarkCancellation = null;
            startButton.Text = $"Start {editorName}";
            foreach (var button in allButtons)
            {
                if (button != startButton)
                {
                    button.IsEnabled = true;
                }
            }
            InteractableBenchmarkCountEntry.IsEnabled = true;
        }
    }

    private static IReadOnlyList<PreparedPreview> CreateBenchmarkPreviews(IReadOnlyList<BenchmarkInteractableElement> elements)
    {
        var previews = new List<PreparedPreview>(elements.Count);
        foreach (var element in elements)
        {
            previews.Add(new PreparedPreview(
                element.Id,
                () => new PreviewImage
                {
                    Source = BenchmarkPreviewImageSource,
                    Aspect = Aspect.AspectFit,
                    Rotation = element.Rotation,
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Fill
                },
                null,
                null));
        }

        return previews;
    }

    private static string FormatInteractableBenchmarkResult(
        string editorName,
        Stopwatch elapsed,
        int updates,
        double latencyTotal,
        double latencyMax,
        double cycleTotal,
        double cycleMax)
    {
        var seconds = elapsed.Elapsed.TotalSeconds;
        var rate = seconds > 0 ? updates / seconds : 0;
        var averageCycle = updates > 1 ? cycleTotal / (updates - 1) : 0;
        return $"{editorName} | Updates: {updates} | rate: {rate:F1}/s\n" +
               $"Update latency avg/max: {latencyTotal / Math.Max(1, updates):F1}/{latencyMax:F1} ms | " +
               $"UI cycle avg/max: {averageCycle:F1}/{cycleMax:F1} ms";
    }

    private sealed class BenchmarkInteractableElement : IInteractableElement
    {
        public BenchmarkInteractableElement(int index, int seed)
        {
            Id = Guid.NewGuid();
            Layer = index;
            Generator = new Random(index * seed);
            DisplayName = $"Element {index + 1}";
            LogicalRect = new InteractiveRect((index % 12) * 150, (index / 12 % 10) * 100, 140, 90);
        }

        public Guid Id { get; }
        public Random Generator { get; }
        public string DisplayName { get; set; }
        public InteractiveRect LogicalRect { get; set; }
        public double Rotation { get; set; }
        public InteractiveElementCapabilities Capabilities { get; } = new();
        public bool IsVisible => true;
        public int Layer { get; }
        public bool IsSelected { get; set; }
    }


    private void TestPage_Loaded(object? sender, EventArgs e)
    {
        Border b = new Border
        {
            WidthRequest = 50,
            HeightRequest = 80,
            BackgroundColor = Colors.Yellow
        };

        PanGestureRecognizer g = new();

        g.PanUpdated += G_PanUpdated;

        b.GestureRecognizers.Add(g);

        DragTester.Children.Add(b);
    }

    #region pan gesture test

    private ConcurrentStack<double> DraggingX = new(), DenoisedX = new();
    private double _origX = 0;
    private DenoiseHelper denoise = new();

    private async void G_PanUpdated(object? sender, PanUpdatedEventArgs e)
    {
        var b = sender as Border;
        if (b is null) return;
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                {
                    DraggingX = new();
                    DenoisedX = new();
                    denoise = new();
                    _origX = b.TranslationX;
                    DraggingTestLabel.Text = $"origX:{_origX}";
                    break;
                }
            case GestureStatus.Running:
                {
                    if (DenoiseOptionBox.IsChecked)
                    {
                        var noNoise = denoise.Process(e.TotalX);
                        b.TranslationX = noNoise + _origX;
                        DraggingTestLabel.Text = $"Dragging X:{e.TotalX}, denoised: {noNoise + _origX}";
                        DraggingX.Push(e.TotalX);
                        DenoisedX.Push(noNoise);
                    }
                    else
                    {
                        DraggingTestLabel.Text = $"Dragging X:{e.TotalX}";
                        b.TranslationX = e.TotalX + _origX;
                        DraggingX.Push(e.TotalX);
                        DenoisedX.Push(0);

                    }


                    break;
                }
            case GestureStatus.Canceled:
            case GestureStatus.Completed:
                {
                    DraggingTestLabel.Text = $"Dragging X:{e.TotalX}";
                    var src = DraggingX.ToList();
                    var dn = DenoisedX.ToList();
                    src.Reverse();
                    List<double> delta = [src[0]];
                    for (int i = 1; i < src.Count; i++)
                    {
                        if (i + 1 >= src.Count) break;
                        delta.Add(src[i + 1] - src[i]);
                    }
                    List<double> denoiseDelta = [dn[0]];
                    for (int i = 1; i < src.Count; i++)
                    {
                        if (i + 1 >= dn.Count) break;
                        denoiseDelta.Add(dn[i + 1] - dn[i]);
                    }
                    //await DisplayAlert("Info", $"avg delta: {delta.Average()}", "ok");
                    var p = Path.Combine(MauiProgram.CachePath, $"dragtest-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.csv");
                    StreamWriter sw = new(p, append: false);
                    sw.WriteLine("i,PositionX,DenoisedX,DeltaX,DenoisedDeltaX");
                    for (int i = 0; i < delta.Count; i++)
                    {
                        sw.WriteLine($"{i},{src[i]},{dn[i]},{delta[i]},{denoiseDelta[i]}");
                    }
                    sw.Dispose();
                    await Share.RequestAsync(new ShareFileRequest
                    {
                        Title = "�����϶���������",
                        File = new ShareFile(p)
                    });
                    break;
                }
        }
    }


    #endregion

    #region openGL test
    private Picture16bpp srcA, srcB;

    private async void OpenGLESStartButton_Clicked(object sender, EventArgs e)
    {
#if ANDROID
        try
        {
            OpenGLESStartButton.IsEnabled = false;
            DeviceDisplay.Current.KeepScreenOn = true;
            await Task.Delay(500); // ȷ��UI����

            Task.WaitAll([
                Task.Run(() =>
                {
                    srcA = new Picture16bpp("/storage/emulated/0/Android/data/com.hexadecimal0x12e.projectframecut/files/@Original_track_a.png");
                }),
                Task.Run(() =>
                {
                    srcB = new Picture16bpp("/storage/emulated/0/Android/data/com.hexadecimal0x12e.projectframecut/files/@Original_track_b.png");
                })
            ]);


            ushort[] uOutR = Array.Empty<ushort>(), uOutG = Array.Empty<ushort>(), uOutB = Array.Empty<ushort>();
            Task RConvertor, GConvertor, BConvertor;
            float[] outA = Array.Empty<float>();
            {

                var tcsA = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);

                var alphaGlView = new projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceView()
                {
                    ShaderSource = ShaderAlphaSrc,
                    Inputs = new float[][]
                    {
                    PackAlpha(srcA.a),
                    PackAlpha(srcB.a)
                    },
                    HeightRequest = 120, // ȷ���з���߶ȴ���Surface
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Start
                };

                // ��ƽ̨��ͼ�����ҳߴ���Чʱ�ٴ�������
                alphaGlView.HandlerChanged += async (s, e2) =>
                {
                    try
                    {
                        if (alphaGlView.Handler is projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceViewHandler handler)
                        {
                            var platformView = handler.PlatformView;
                            if (platformView != null)
                            {
                                await platformView.WaitUntilReadyAsync();

                                // ����Ϊ���С���ȴ�һ�γߴ�仯��ȷ�������̶߳���/��ȡ��
                                if (alphaGlView.Width <= 0 || alphaGlView.Height <= 0)
                                {
                                    var tcsSize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                    await MainThread.InvokeOnMainThreadAsync(() =>
                                    {
                                        if (alphaGlView.Width > 0 && alphaGlView.Height > 0)
                                        {
                                            tcsSize.TrySetResult();
                                            return;
                                        }
                                        void OnSizeChanged(object? _, EventArgs __)
                                        {
                                            if (alphaGlView.Width > 0 && alphaGlView.Height > 0)
                                            {
                                                alphaGlView.SizeChanged -= OnSizeChanged;
                                                tcsSize.TrySetResult();
                                            }
                                        }
                                        alphaGlView.SizeChanged += OnSizeChanged;
                                    });
                                    await tcsSize.Task;
                                }

                                var res = (float[])await platformView.RunComputeAsync(projectFrameCut.Render.HwAccelEngine.Platforms.Android.GLComputeView.OutputElementType.Float32);
                                tcsA.TrySetResult(res);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"{ex.GetType().Name} Error during alpha computation: {ex.Message}");
                        tcsA.TrySetException(ex);
                    }
                };

                ComputeView.Children.Clear();
                ComputeView.Add(alphaGlView);

                outA = await tcsA.Task; // ������UI�̼߳���
                Debug.WriteLine($"Alpha computation completed, avg :{MemoryMarshal.Cast<float, Half>(outA.AsSpan()).Slice(0, srcA.Pixels).ToArray().Average(a => (float)a)} first 5 distincted result:{string.Join(',', outA.Distinct().Take(5))}");

            } //A

            float[] outR = Array.Empty<float>();

            {
                var tcsR = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);

                var RGlView = new projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceView()
                {
                    ShaderSource = ShaderColorSrc,
                    Inputs = new float[][]
                    {
                        PackAlpha(srcA.a),
                        srcA.r.Select(Convert.ToSingle).ToArray(),
                        PackAlpha(srcB.a),
                        srcB.r.Select(Convert.ToSingle).ToArray()
                    },
                    HeightRequest = 120, // ȷ���з���߶ȴ���Surface
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Start
                };

                // ��ƽ̨��ͼ�����ҳߴ���Чʱ�ٴ�������
                RGlView.HandlerChanged += async (s, e2) =>
                {
                    try
                    {
                        if (RGlView.Handler is projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceViewHandler handler)
                        {
                            var platformView = handler.PlatformView;
                            if (platformView != null)
                            {
                                await platformView.WaitUntilReadyAsync();

                                // ����Ϊ���С���ȴ�һ�γߴ�仯��ȷ�������̶߳���/��ȡ��
                                if (RGlView.Width <= 0 || RGlView.Height <= 0)
                                {
                                    var tcsSize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                    await MainThread.InvokeOnMainThreadAsync(() =>
                                    {
                                        if (RGlView.Width > 0 && RGlView.Height > 0)
                                        {
                                            tcsSize.TrySetResult();
                                            return;
                                        }
                                        void OnSizeChanged(object? _, EventArgs __)
                                        {
                                            if (RGlView.Width > 0 && RGlView.Height > 0)
                                            {
                                                RGlView.SizeChanged -= OnSizeChanged;
                                                tcsSize.TrySetResult();
                                            }
                                        }
                                        RGlView.SizeChanged += OnSizeChanged;
                                    });
                                    await tcsSize.Task;
                                }

                                var res = (float[])await platformView.RunComputeAsync(projectFrameCut.Render.HwAccelEngine.Platforms.Android.GLComputeView.OutputElementType.Float32);
                                tcsR.TrySetResult(res);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"{ex.GetType().Name} Error during alpha computation: {ex.Message}");
                        tcsR.TrySetException(ex);
                    }
                };

                ComputeView.Children.Clear();
                ComputeView.Add(RGlView);

                outR = await tcsR.Task; // ������UI�̼߳���
                RConvertor = new(() =>
                {
                    uOutR = outR.Select(Convert.ToUInt16).ToArray();
                });
                RConvertor.Start();
                Debug.WriteLine($"Red computation completed, avg :{outR.Average()} first 5 distincted result:{string.Join(',', outR.Distinct().Take(5))}");

            } //R


            float[] outG = Array.Empty<float>();

            {
                var tcsG = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);

                var GGlView = new projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceView()
                {
                    ShaderSource = ShaderColorSrc,
                    Inputs = new float[][]
                    {
                        PackAlpha(srcA.a),
                        srcA.g.Select(Convert.ToSingle).ToArray(),
                        PackAlpha(srcB.a),
                        srcB.g.Select(Convert.ToSingle).ToArray()
                    },
                    HeightRequest = 120, // ȷ���з���߶ȴ���Surface
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Start
                };

                // ��ƽ̨��ͼ�����ҳߴ���Чʱ�ٴ�������
                GGlView.HandlerChanged += async (s, e2) =>
                {
                    try
                    {
                        if (GGlView.Handler is projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceViewHandler handler)
                        {
                            var platformView = handler.PlatformView;
                            if (platformView != null)
                            {
                                await platformView.WaitUntilReadyAsync();

                                // ����Ϊ���С���ȴ�һ�γߴ�仯��ȷ�������̶߳���/��ȡ��
                                if (GGlView.Width <= 0 || GGlView.Height <= 0)
                                {
                                    var tcsSize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                    await MainThread.InvokeOnMainThreadAsync(() =>
                                    {
                                        if (GGlView.Width > 0 && GGlView.Height > 0)
                                        {
                                            tcsSize.TrySetResult();
                                            return;
                                        }
                                        void OnSizeChanged(object? _, EventArgs __)
                                        {
                                            if (GGlView.Width > 0 && GGlView.Height > 0)
                                            {
                                                GGlView.SizeChanged -= OnSizeChanged;
                                                tcsSize.TrySetResult();
                                            }
                                        }
                                        GGlView.SizeChanged += OnSizeChanged;
                                    });
                                    await tcsSize.Task;
                                }

                                var res = (float[])await platformView.RunComputeAsync(projectFrameCut.Render.HwAccelEngine.Platforms.Android.GLComputeView.OutputElementType.Float32);
                                tcsG.TrySetResult(res);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"{ex.GetType().Name} Error during alpha computation: {ex.Message}");
                        tcsG.TrySetException(ex);
                    }
                };

                ComputeView.Children.Clear();
                ComputeView.Add(GGlView);

                outG = await tcsG.Task; // ������UI�̼߳���
                GConvertor = new(() =>
                {
                    uOutG = outG.Select(Convert.ToUInt16).ToArray();
                });
                GConvertor.Start();
                Debug.WriteLine($"Green computation completed, avg :{outG.Average()} first 5 distincted result:{string.Join(',', outG.Distinct().Take(5))}");

            } //G

            float[] outB = Array.Empty<float>();

            {
                var tcsB = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);

                var BGLView = new projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceView()
                {
                    ShaderSource = ShaderColorSrc,
                    Inputs = new float[][]
                    {
                        PackAlpha(srcA.a),
                        srcA.b.Select(Convert.ToSingle).ToArray(),
                        PackAlpha(srcB.a),
                        srcB.b.Select(Convert.ToSingle).ToArray()
                    },
                    HeightRequest = 120, // ȷ���з���߶ȴ���Surface
                    HorizontalOptions = LayoutOptions.Fill,
                    VerticalOptions = LayoutOptions.Start,
                    JobID = "Blue"
                };

                // ��ƽ̨��ͼ�����ҳߴ���Чʱ�ٴ�������
                BGLView.HandlerChanged += async (s, e2) =>
                {
                    try
                    {
                        if (BGLView.Handler is projectFrameCut.Render.HwAccelEngine.Platforms.Android.NativeGLSurfaceViewHandler handler)
                        {
                            var platformView = handler.PlatformView;
                            if (platformView != null)
                            {
                                await platformView.WaitUntilReadyAsync();

                                // ����Ϊ���С���ȴ�һ�γߴ�仯��ȷ�������̶߳���/��ȡ��
                                if (BGLView.Width <= 0 || BGLView.Height <= 0)
                                {
                                    var tcsSize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                    await MainThread.InvokeOnMainThreadAsync(() =>
                                    {
                                        if (BGLView.Width > 0 && BGLView.Height > 0)
                                        {
                                            tcsSize.TrySetResult();
                                            return;
                                        }
                                        void OnSizeChanged(object? _, EventArgs __)
                                        {
                                            if (BGLView.Width > 0 && BGLView.Height > 0)
                                            {
                                                BGLView.SizeChanged -= OnSizeChanged;
                                                tcsSize.TrySetResult();
                                            }
                                        }
                                        BGLView.SizeChanged += OnSizeChanged;
                                    });
                                    await tcsSize.Task;
                                }

                                var res = (float[])await platformView.RunComputeAsync(projectFrameCut.Render.HwAccelEngine.Platforms.Android.GLComputeView.OutputElementType.Float32);
                                tcsB.TrySetResult(res);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"{ex.GetType().Name} Error during alpha computation: {ex.Message}");
                        tcsB.TrySetException(ex);
                    }
                };

                ComputeView.Children.Clear();
                ComputeView.Add(BGLView);

                outB = await tcsB.Task; // ������UI�̼߳���
                BConvertor = new(() =>
                {
                    uOutB = outB.Select(Convert.ToUInt16).ToArray();
                });
                BConvertor.Start();
                Debug.WriteLine($"Blue computation completed, avg :{outB.Average()} first 5 distincted result:{string.Join(',', outB.Distinct().Take(5))}");

            } //B
            Debug.WriteLine("Waiting for convertor done...");
            Task.WaitAll(RConvertor, GConvertor, BConvertor);
            Debug.WriteLine("Writing result...");
            var outPic = new Picture16bpp(srcA.Width, srcA.Height)
            {
                r = uOutR,
                g = uOutG,
                b = uOutB,
                a = MemoryMarshal.Cast<float, Half>(outA.AsSpan()).Slice(0, srcA.Pixels).ToArray(),
                HasAlphaChannel = true
            };

            var path = $"/storage/emulated/0/Android/data/com.hexadecimal0x12e.projectframecut/files/out-{DateTime.Now:yyyy-MM-dd-hh-mm-ss}.png";
            outPic.SaveToPng(path);

            ResultImage.Source = ImageSource.FromFile(path);


            //MemoryStream ms = new();

            //outPic.SaveAsPng8bpp(ms);

            //using (var fs = new FileStream(, FileMode.Create, FileAccess.ReadWrite))
            //{
            //    ms.CopyTo(fs);
            //}

            ////outPic.SaveAsPng16bpp("/storage/emulated/0/Android/data/com.hexadecimal0x12e.projectframecut/files/1.png", new PngEncoder());

            //ResultImage.Source = ImageSource.FromStream(() => ms);

            Debug.WriteLine("Image seted");



        }
        finally
        {
            OpenGLESStartButton.IsEnabled = true;
            DeviceDisplay.Current.KeepScreenOn = false;
        }
#else
        await DisplayAlert("��ʾ", "�˹���Ŀǰ���� Android �Ͽ��á�", "ȷ��");
#endif
    }

    private static float[] PackAlpha(Half[] source)
    {
        var buffer = new float[source.Length];
        source.AsSpan().CopyTo(MemoryMarshal.Cast<float, Half>(buffer.AsSpan()));
        return buffer;
    }

    public string ShaderAlphaSrc =
        $$"""
        {{"#"}}version 310 es
        {{"#"}}extension GL_EXT_shader_explicit_arithmetic_types_float16 : require
        {{"#"}}extension GL_EXT_shader_16bit_storage : require
        precision highp float;
        precision highp int;
        layout(local_size_x = 256) in;

        // ���룺a, aAlpha, b, bAlpha
        layout(std430, binding = 0) buffer AAlphaBuffer { float16_t aAlpha[]; };
        layout(std430, binding = 1) buffer BAlphaBuffer { float16_t bAlpha[]; };

        layout(std430, binding = 6) buffer CAlphaBuffer { float16_t cAlpha[]; };

        void main() {
            uint i = gl_GlobalInvocationID.x;
            if (i >= uint(aAlpha.length() / 2)) return;

            float16_t aA = aAlpha[i];
            float16_t bA = bAlpha[i];

            if (aA == float16_t(1.0)) {
                cAlpha[i] = float16_t(1.0);
            } else if (aA <= float16_t(0.05)) {
                cAlpha[i] = bA;
            } else {
                float16_t outA = aA + bA * (float16_t(1.0) - aA);
                if (outA < float16_t(1e-6)) {
                    cAlpha[i] = float16_t(0.0);
                } else {
                    cAlpha[i] = outA;
                }
            }
        }
        """;

    public string ShaderColorSrc =
        $$"""
        {{"#"}}version 310 es
        {{"#"}}extension GL_EXT_shader_explicit_arithmetic_types_float16 : require
        {{"#"}}extension GL_EXT_shader_16bit_storage : require
        precision highp float;
        precision highp int;
        layout(local_size_x = 256) in;

        layout(std430, binding = 0) buffer AAlphaBuffer { float16_t aAlpha[]; };
        layout(std430, binding = 1) buffer ABuffer { float a []; };
        
        layout(std430, binding = 2) buffer BAlphaBuffer { float16_t bAlpha []; };
        layout(std430, binding = 3) buffer BBuffer { float b []; };
        
        layout(std430, binding = 6) buffer CAlphaBuffer { float c []; };

        void main()
        {
            uint i = gl_GlobalInvocationID.x;
            if (i >= uint(a.length())) return;

            float16_t aA = aAlpha[i];
            float16_t bA = bAlpha[i];

            if (aA == float16_t(1.0))
            {
                c[i] = a[i];
            }
            else if (aA <= float16_t(0.05))
            {
                c[i] = b[i];
            }
            else
            {
                float16_t outA = aA + bA * (float16_t(1.0) - aA);
                if (outA < float16_t(1e-6))
                {
                    c[i] = 0.0;
                }
                else
                {
                    float aC = a[i] * float(aA) / float(outA);
                    float bC = b[i] * float(bA * (float16_t(1.0) - aA)) / float(outA);
                    float outC = aC + bC;
                    outC = clamp(outC, 0.0, 65535.0); // ushort.MaxValue
                    c[i] = outC;
                }
            }
        }
        """;

    #endregion

    #region render
    private async void HDRTestButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            var f = HDRPictureFP16.GenerateSolidColor(2560, 1440, (Half).5f, (Half).5f, (Half).5f, Half.One, Half.One, (Half)10000);
            var w = new HDRVideoWriterFP16
            {
                OutputPath = Path.Combine(MauiProgram.CachePath, $"hdrtest-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.mp4"),
                Width = 2560,
                Height = 1440,
                FramePerSecond = 30,
                CodecName = "libx265",
                PixelFormat = AVPixelFormat.AV_PIX_FMT_YUV420P10LE.ToString()
            };
            w.Initialize();
            TextClip c = new TextClip { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), Name = "1" };
            TextEntry te = new TextEntry
            {
                FillR = 65535,
                FillG = 65535,
                FillB = 65535,
                FillA = Half.One,
                FontName = "Arial",
                X = 50,
                Y = 50,
                FontSize = 120,
                Text = "",
            };
            f.Brightness = new Half[f.Pixels];
            for (int idx = 0; idx < f.Pixels; idx++)
            {
                int x = idx % f.Width;
                if (f.Width > 1)
                {
                    float center = (f.Width - 1) * 0.5f;
                    float distanceToCenter = MathF.Abs(x - center);
                    float normalized = center > 0 ? distanceToCenter / center : 1f;
                    // Center stays darkest; both sides brighten smoothly.
                    f.Brightness[idx] = (Half)MathF.Pow(normalized, 0.6f);
                }
                else
                {
                    f.Brightness[idx] = Half.One;
                }
            }
            f.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));

            for (int i = 0; i < 1; i++)
            {
                c.TextEntries = [te with { Text = $"Frame {i}" }];
                var textFrame = c.GetFrameRelativeToStartPointOfSource(0U, 2560, 1440, IPicture.PicturePixelMode.Float16Picture);
                textFrame.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-textFrame-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
                var t = HDRPictureFP16.ToHDRPictureBySignal(textFrame, 5000);
                Log(t.GetDiagnosticsInfo());
                t.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-t-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
                var r = ClassicOverlayMixture.Default.Mix(f, t, IPicture.PicturePixelMode.Float16Picture);
                r.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-r-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
                w.Append(r);
                Log($"Wrote frame {i}, r:{r.GetDiagnosticsInfo()}");
            }
            w.Finish();
        }
        catch (Exception ex)
        {
            if (await DisplayAlertAsync(Title, Localized._ExceptionTemplate(ex), "throw", "ok")) throw;
        }
    }

    private async void HDRTestButton2_Clicked(object sender, EventArgs e)
    {
        var f = HDRPictureFP16.GenerateSolidColor(2560, 1440, (Half).5f, (Half).5f, (Half).5f, Half.One, Half.One, (Half)10000);
        f.Brightness = new Half[f.Pixels];
        for (int idx = 0; idx < f.Pixels; idx++)
        {
            f.Brightness[idx] = (Half)Random.Shared.NextSingle();
        }
        var fThrowBrightness = new PictureFP16(f)
        {
            r = f.r,
            g = f.g,
            b = f.b,
            a = f.a
        };
        fThrowBrightness.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-throwBrightness-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
        var fNormalizeBrigtnessToRGB = f.DegradeToSDR(HDRImageDegradeToSDRMode.NormalizeBrightnessToRGB);
        fNormalizeBrigtnessToRGB.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-normalizeBrightnessToRGB-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
        var fReplaceAlpha = new PictureFP16(f)
        {
            r = f.r,
            g = f.g,
            b = f.b,
            a = f.Brightness
        };
        fReplaceAlpha.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-replaceAlpha-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
        var fReplaceAlphaAndComposeMask = ClassicOverlayMixture.Default.Mix(fThrowBrightness, new PictureFP16(f)
        {
            r = Enumerable.Repeat(Half.Zero, f.Pixels).ToArray(),
            g = Enumerable.Repeat(Half.Zero, f.Pixels).ToArray(),
            b = Enumerable.Repeat(Half.Zero, f.Pixels).ToArray(),
            a = f.Brightness.Select(c => Half.Clamp(Half.One - c, Half.Zero, Half.One)).ToArray()
        }, IPicture.PicturePixelMode.Float16Picture);
        fReplaceAlphaAndComposeMask.SaveToPng(Path.Combine(MauiProgram.CachePath, $"hdrtest-replaceAlphaAndComposeMask-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.png"));
        var w = new HDRVideoWriterFP16
        {
            OutputPath = Path.Combine(MauiProgram.CachePath, $"hdrtest-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.mp4"),
            Width = 2560,
            Height = 1440,
            FramePerSecond = 30,
            CodecName = "libx265",
            PixelFormat = AVPixelFormat.AV_PIX_FMT_YUV420P10LE.ToString()
        };
        w.Initialize();
        w.Append(f);
        w.Finish();
    }

    private async void TestFFmpegButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            var vidFile = await FileSystemService.PickFileAsync();
            if (string.IsNullOrWhiteSpace(vidFile)) vidFile = await DisplayPromptAsync("info", "input src path");
            if (string.IsNullOrWhiteSpace(vidFile)) return;
            if (!uint.TryParse(await DisplayPromptAsync(Localized._Info, "input frame index", initialValue: "0", keyboard: Keyboard.Numeric) ?? "", out var idx)) return;
            if (await DisplayAlertAsync(Title, "Use HDR?", "yes", "no"))
            {
                var src = new HDRDecoderContextFP16(vidFile);
                src.Initialize();
                IPicture frame = src.GetHDRFrame(idx);
                if (frame is not HDRPictureFP16 h)
                {
                    await DisplayAlertAsync(Title, "Failed to decode HDR frame, got non-HDR picture.", "ok");
                    return;
                }
                HDROutputPreview.IsVisible = true;
                NormalizeBrightnessToRGBOutputImage.Source = ImageSource.FromStream(() =>
                {
                    MemoryStream ms = new();
                    h.DegradeToSDR(HDRImageDegradeToSDRMode.NormalizeBrightnessToRGB).SaveToPng(ms);
                    ms.Position = 0;
                    return ms;
                });
                OverlayMaskFromBrightnessOutputImage.Source = ImageSource.FromStream(() =>
                {
                    MemoryStream ms = new();
                    h.DegradeToSDR(HDRImageDegradeToSDRMode.OverlayMaskFromBrightness).SaveToPng(ms);
                    ms.Position = 0;
                    return ms;
                });
                DiscardBrightnessChannelOutputImage.Source = ImageSource.FromStream(() =>
                {
                    MemoryStream ms = new();
                    h.DegradeToSDR(HDRImageDegradeToSDRMode.DiscardBrightnessChannel).SaveToPng(ms);
                    ms.Position = 0;
                    return ms;
                });
                LogDiagnostic(h.GetDiagnosticsInfo());
            }
            else
            {
                var src = PluginManager.CreateVideoSource(vidFile);
                var frame = src.GetFrame(idx);
                LogDiagnostic(frame.GetDiagnosticsInfo());
                PlaceResizeTestImage.Source = ImageSource.FromStream(() =>
                {
                    MemoryStream ms = new();
                    frame.SaveToPng(ms);
                    ms.Position = 0;
                    return ms;
                });
            }
        }
        catch (Exception ex)
        {
            if (await DisplayAlertAsync(Title, Localized._ExceptionTemplate(ex), "throw", "ok")) throw;
        }
    }

    private void ContextMenuTestBtn_Clicked(object sender, EventArgs e)
    {
        void dialog(string msg) => Dispatcher.Dispatch(async () => await DisplayAlertAsync("info", msg, "ok"));
#if WINDOWS
        WindowsContextMenuBuilder b = new();
        b.AddCommand("Command 1", () => dialog("You clicked 1")).AddSeparator().AddCommand("Command 2", () => dialog("You clicked 2")).AddCommand("command 3", async () =>
        {
            await Task.Delay(500);
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                var window = Microsoft.Maui.Controls.Application.Current?.Windows[0];
                if (window?.Handler?.PlatformView is Microsoft.UI.Xaml.Window nativeWindow)
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWindow);
                    WinUI.App.SetForegroundWindow(hwnd);
                    WinUI.App.SetFocus(hwnd);
                    WinUI.App.FlashWindow(hwnd, true);
                }
                WinUI.App.MessageBeep(0x00000040);
            });
        });
        b.TryShow(ContextMenuTestBtn);
#endif
    }

    private void MuxVideoTestBtn_Clicked(object sender, EventArgs e)
    {
        VideoAudioMuxer.MuxFromFiles(@"D:\code\playground\projectFrameCut\RenderCache\A Short Project 1_20260101_164404.mp4", @"D:\code\playground\projectFrameCut\RenderCache\A Short Project 1_20260101_164404.wav", @"D:\code\playground\projectFrameCut\output1.mp4", true);

    }


    private async void ReEncodeButton_Clicked(object sender, EventArgs e)
    {
        var vidFile = await FileSystemService.PickFileAsync();
        if (string.IsNullOrWhiteSpace(vidFile)) vidFile = await DisplayPromptAsync("info", "input src path");
        if (string.IsNullOrWhiteSpace(vidFile)) return;
        var outputPath = Path.Combine(MauiProgram.CachePath, $"reencode-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.mp4");
        var src = PluginManager.CreateVideoSource(vidFile);
        var dest = new VideoWriterHWAccelFP16
        {
            CodecName = "libx264",
            FramePerSecond = (int)src.Fps,
            Width = src.Width,
            Height = src.Height,
            PixelFormat = AVPixelFormat.AV_PIX_FMT_YUV420P.ToString(),
            OutputPath = outputPath
        };
        dest.Initialize();
        for(uint i = 0;i < src.TotalFrames; i++)
        {
            Log($"{i} of {src.TotalFrames} done");
            dest.Append(src.GetFrame(i));
        }
        dest.Finish();
        dest.Dispose();
        src.Dispose();
    }

    private async void BenchmarkButton_Clicked(object sender, EventArgs e)
    {
        await Navigation.PushAsync(new BenchmarkPage());
    }
    #endregion

    #region PropertyPanelBuilder test
    PropertyPanelBuilder ppb = new();
    private void AddPPBButton_Clicked(object sender, EventArgs e)
    {
        ppb = new PropertyPanelBuilder()
        {
            DefaultPadding = new Thickness(PPBPaddingSlider.Value),
            WidthOfContent = SettingsManager.GetSettingAs<int>("ui_defaultWidthOfContent", 1) // PPBRatioSlider.Value
        }
        .AddText(new TitleAndDescriptionLineLabel("ppb Test", "a example of PropertyPanelBuilder", 32))
        .AddText("This is a test", fontSize: 16, fontAttributes: FontAttributes.Bold)
        .AddEntry("testEntry", "Test Entry:", "text", "Enter something...", EntrySeter: (entry) =>
        {
            entry.WidthRequest = 200;
        })
        .AddSlider("testSlider", "Test Slider:", 0, 100, 50)
        .AddSeparator(null)
        .AddCheckbox("testCheckbox", "Test Checkbox:", false)
        .AddCheckbox("testSwitch", "Test Switch:", true)
        .AddSeparator(null)
        .AddButton("testButton", "Click me!")
        .AddText(new projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.InfoSingleLineLabel("abcdef", "ghijklm"))
        .AddText(new projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.InfoSingleLineLabel("abcdef222", "ghijklm111"))
        .AddCustomChild("pick a date", (c) =>
        {
            var picker = new DatePicker
            {
                WidthRequest = 200,
                Date = DateTime.Now,
            };
            picker.DateSelected += (s, e) => c(e.NewDate.ToString() ?? "unknown");
            return picker;
        }, "testDatePicker", DateTime.Now.ToString("G"))
        .AddSeparator()
        .AddIconTitleDescriptionCard("icon test", "This is an icon title description card.", "This is a longer description for the icon title description card to demonstrate how it looks like in the panel.", "icon_add", 48, 48)
        .AddCustomChild(new Rectangle
        {
            WidthRequest = 100,
            HeightRequest = 500,
            Fill = Colors.Green
        })
        .ListenToChanges(async (s, e) =>
        {
            await DisplayAlertAsync("Property Changed", $"Property '{e.Id}' changed from '{e.OriginValue}' to '{e.Value}'", "OK");
        });
        PpbTestGrid.Content = ppb.Build();


    }

    private void PPBPaddingSlider_DragCompleted(object sender, EventArgs e)
    {
        Dispatcher.Dispatch(() =>
        {
            ppb.DefaultPadding = PPBPaddingSlider.Value;
            PpbTestGrid.Content = ppb.Build();
        });
    }

    private async void ExportPPBDataButton_Clicked(object sender, EventArgs e)
    {
        if (PpbTestGrid.Content is null) return;
        ControlTreeHelper h = new(PpbTestGrid.Content);
        var controls = h.GetAllValues();
        ControlIdPicker.ItemsSource = controls.Select(c => c.Key).ToList();
        ControlIdPicker.SelectedIndexChanged += (s, e) =>
        {
            if (ControlIdPicker.SelectedItem is string selectedId && h.GetAllItems().TryGetValue(selectedId, out var control) && control is not null)
            {
                ControlValueEntry.Text = control?.Value?.ToString() ?? "null";
                ControlValueEntry.IsReadOnly = !control.IsWritable;
            }
        };
        //await DisplayAlertAsync("PPB Data", string.Join("\n", h.GetAllItems().Where(c => c.Value.IsWritable).Select(c => $"{c.Key}: {c.Value}")) + "\r\n\r\n---\r\n\r\n" + string.Join("\n", h.GetAllItems().Select(c => $"{c.Key}: {c.Value}")), "OK");
    }

    private void SetValueButton_Clicked(System.Object sender, System.EventArgs e)
    {
        if (PpbTestGrid.Content is null) return;
        var selectedId = ControlIdPicker.SelectedItem as string;
        ControlTreeHelper h = new(PpbTestGrid.Content);
        if (h.GetAllItems().TryGetValue(selectedId ?? "", out var control) && control is not null && control.IsWritable)
        {
            control.Set(ControlValueEntry.Text);
        }

    }
    ControllablePropertyPanelBuilderControlToken<string> token1, token2;

    private void AddPPBV2Button_Clicked(object sender, EventArgs e)
    {
        ControllablePropertyPanelBuilder cppb = new()
        {
            DefaultPadding = new Thickness(PPBPaddingSlider.Value),
            WidthOfContent = SettingsManager.GetSettingAs<int>("ui_defaultWidthOfContent", 1)
        };
        AggregatedControllablePropertyPanelBuilderControlToken t = new();
        t.ListenToChanges(args =>
        {
            string value = args.Token is ControllablePropertyPanelBuilderControlToken<string> strToken ? strToken.Value : "<unknown>";
            ControlPPBV2Button.Text = $"Property '{args.Token.Id}' changed at {DateTime.Now:HH:mm:ss} to {value}";
        });

        bool settingDateFromToken = false;
        var datePickerDefault = DateTime.Now.ToString("G");

        PpbTestGrid.Content = cppb.Controls
            .AddText(new TitleAndDescriptionLineLabel("cppb (aka ppbv2) Test", "a example of ControllablePropertyPanelBuilder", 32))
            .Controls.AddText("This is a test", fontSize: 16, fontAttributes: FontAttributes.Bold)
            .Controls.AddEntry("Test Entry:", "text", "Enter something...", entry =>
            {
                entry.WidthRequest = 200;
            })
                .SetId("testEntry")
                .Assign(out token1)
            .Controls.AddSlider("Test Slider:", 0, 100, 50)
                .RegisterTo(t.RegisterAs("1"))
            .Controls.AddSeparator()
            .Controls.AddCheckbox("Test Checkbox:", false)
                .RegisterTo(t.RegisterAs("2"))
            .Controls.AddCheckbox("Test Switch:", true)
            .Controls.AddSeparator()
            .Controls.AddButton("Click me!")
            .Controls.AddText(new projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.InfoSingleLineLabel("abcdef", "ghijklm"))
            .Controls.AddText(new projectFrameCut.ApplicationAPIBase.Views.PropertyPanelBuilders.InfoSingleLineLabel("abcdef222", "ghijklm111"))
            .Controls.AddChildFromBuilder("pick a date", token =>
            {
                var picker = new DatePicker
                {
                    WidthRequest = 200,
                    Date = DateTime.Now,
                };
                picker.DateSelected += (_, dateArgs) =>
                {
                    if (!settingDateFromToken)
                        token.InvokeUpdated(dateArgs.NewDate.ToString(), dateArgs.OldDate.ToString());
                };
                return picker;
            }, picker => picker.Date.ToString(), (picker, value) =>
            {
                if (DateTime.TryParse(value, out var date))
                {
                    settingDateFromToken = true;
                    try
                    {
                        picker.Date = date;
                    }
                    finally
                    {
                        settingDateFromToken = false;
                    }
                }
            }, datePickerDefault)
                .SetId("1111")
                .ListenToChanges(async args => await DisplayAlertAsync("Property Changed", $"Property '{args.Token.Id}' changed from '{args.OldValue}' to '{args.NewValue}'", "OK"))
                .Assign(out token2)
            .Controls.AddSeparator()
            .Controls.AddIconTitleDescriptionCard(
                projectFrameCut.ApplicationAPIBase.Helpers.ImageHelper.LoadFromAsset("icon_add"),
                "icon test",
                "This is a longer description for the icon title description card to demonstrate how it looks like in the panel.",
                IconSetter: icon =>
                {
                    icon.WidthRequest = 48;
                    icon.HeightRequest = 48;
                })
            .Controls.AddCustomChild(new Rectangle
            {
                WidthRequest = 100,
                HeightRequest = 500,
                Fill = Colors.Green
            })
            .Controls.Build();
    }

    private void ControlPPBV2Button_Clicked(object sender, EventArgs e)
    {
        token1.Value = "hello";
        token2.Header = "world";
        token1.IsEnabled = !token1.IsEnabled;
    }
    private void ControlPPBV2Button2_Clicked(object sender, EventArgs e)
    {
        token1.IsVisible = !token1.IsVisible;
    }

    #endregion

    #region runtime
    private async void TestCrashButton_Clicked(object sender, EventArgs e)
    {
        var type = await DisplayActionSheetAsync("Choose a favor you'd like", "Cancel", null, "Environment.FailFast", "Native(null pointer)", "Managed(NullReferenceException)");
        switch (type)
        {
            case "Native(null pointer)":
#if ANDROID
                throw new Java.Lang.NullPointerException("test crash from native code");
#elif iDevices

#elif WINDOWS
                IntPtr ptr = IntPtr.Zero;
                Marshal.WriteInt32(ptr, 42);
#endif
                break;
            case "Managed(NullReferenceException)":
                throw new NullReferenceException("test crash");
            case "Environment.FailFast":
                Environment.FailFast("test crash");
                break;
        }


    }

    private async void StuckInUIThreadButton_Clicked(object sender, EventArgs e)
    {
        var type = await DisplayActionSheetAsync("Choose a flavor you'd like", "Cancel", null, "Dispatcher.Dispatch", "MainThread.BeginInvokeOnMainThread", "In current context");
        switch (type)
        {
            case "Dispatcher.Dispatch":
                Dispatcher.Dispatch(() =>
                {
                    Thread.Sleep(50000);
                });
                break;
            case "MainThread.BeginInvokeOnMainThread":
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    Thread.Sleep(50000);
                });
                break;
            case "In current context":
                Thread.Sleep(50000);
                break;
        }
    }

    private void ReadSettingButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            var std = Preferences.Get("App_Channel", "none");
            DisplayAlertAsync("Setting Value", $"app_channel: {std}", "ok");
            Preferences.Set("App_Channel", "none");
        }
        catch { }
    }

    private async void WinUIDiagTestBtn_Clicked(object sender, EventArgs e)
    {
#if WINDOWS
        Microsoft.UI.Xaml.Controls.ContentDialog diag = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = "WinUI ContentDialog Test",
            Content = "This is a test of WinUI ContentDialog in .NET MAUI.",
            CloseButtonText = "Close",
            PrimaryButtonText = "Primary",
            SecondaryButtonText = "Secondary"
        };

        var services = Application.Current?.Handler?.MauiContext?.Services;
        var dialogueHelper = services?.GetService(typeof(projectFrameCut.Platforms.Windows.IDialogueHelper)) as projectFrameCut.Platforms.Windows.IDialogueHelper;
        if (dialogueHelper != null)
        {
            var r = await dialogueHelper.ShowContentDialogue(diag);
            await DisplayAlert(Title, $"You selected {r}", "ok");
        }
#endif
    }


    private void OpenTestWindowButton_Clicked(object sender, EventArgs e)
    {
        View makeWindowContent(int level, MultiWindowItem item)
        {
            return new VerticalStackLayout
            {
                Children =
                {
                    new Label { Text = $"This window is in level {level + 1}\r\nA random number:{Random.Shared.Next()}" },
                    new Button { Text = "Back", Command = new Command(() =>
                    {
                        if (item.CanGoBack)
                        {
                            item.GoBack();
                        }
                    })},
                    new Button { Text = "Front", Command = new Command(() => item.NavigateTo(makeWindowContent(level+1, item)) )},
                    new Button {Text = "Prompt", Command = new Command(async () =>
                    {
                        var result = await item.DisplayAlertAsync("Action", "ok?", "yes", "no");
                        await DisplayAlertAsync(Title, result.ToString(), "ok");
                    })},
                    new Button {Text = "ActionSheet", Command = new Command(async () =>
                    {
                        var result = await item.DisplayActionSheetAsync("Options", "no", "destruct", TextServices.DummyStrings);
                        await DisplayAlertAsync(Title, result?.ToString() ?? "null input, may user cancelled.", "ok");
                    })},
                    new Button {Text = "Input", Command = new Command(async () =>
                    {
                        var result = await item.DisplayPromptAsync("Action", "Input some text", "yes", "no");
                        await DisplayAlertAsync(Title, result?.ToString() ?? "null input, may user cancelled.", "ok");
                    })},
                    new Button {Text = "DraftPage", Command = new Command(async () =>
                    {
                        item.Content = new DraftPage().Content;
                    })}
                }
            };
        }
        var myWindow = new MultiWindowItem
        {
            WidthRequest = 400,
            HeightRequest = 300,
            IsPopOutVisible = true
        };
        myWindow.Content = makeWindowContent(0, myWindow);
        myWindow.Title = $"Test Window {++windowCount}";


        myMultiWindowView.AddWindow(myWindow);
    }

    #endregion

    #region text

    private async Task LoadFontPickerAsync()
    {
        var items = TextHelper.BuildSystemFontItems(preferredLocale: null);
        var ordered = await items.OrderByPronounceAsync(c => c.DisplayName);
        TextPicker.FontsSource = ordered;
        TextPicker.Title = $"Fonts ({ordered.Count()})";
    }

    private async void LoadFontButton_Clicked(object sender, EventArgs e)
    {
        TextPicker.PreviewRenderer = TextServices.RenderFontPreviewAsync;

        TextClipFontRegistry.Initialize();
        await LoadFontPickerAsync();

        TextPicker.SelectedFontChanged += async (s, e) =>
        {
            await DisplayAlertAsync(Title, JsonSerializer.Serialize(e.InnerFont, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, }), "ok");

        };

        LoadFontButton.IsEnabled = false;
    }


    private async void TestOrderButton_Clicked(object sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(InputEditor.Text)) return;
        var lines = InputEditor.Text.Split(["\r", "\n", "\r\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var loc = string.IsNullOrWhiteSpace(LocateInputer.Text) ? Localized._LocaleId_ : LocateInputer.Text.Trim();
        var ordered = lines.OrderBy(async a => await TextServices.GetPronounceForOrdering(a, loc)).GroupBy(TextHelper.DetectTextLanguage).OrderByDescending(g => g.Count()).SelectMany(c => c).ToList();
        InputEditor.Text = string.Join(Environment.NewLine, ordered);
        TestOrderButton.Text = "Order done";

    }

    private async void TestFontPropReaderButton_Clicked(object sender, EventArgs e)
    {
        var info = TextHelper.CreateFontInfo("1", @"C:\Windows\Fonts\msyhbd.ttc");
        foreach (var item in info)
        {
            await DisplayAlertAsync(Title, JsonSerializer.Serialize(item.InnerFont, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), "ok");
        }
    }
    #endregion


    #region misc

    private void MetalRenderStartButton_Clicked(object sender, EventArgs e)
    {

    }

    private void TaskbarOptionPicker_SelectedIndexChanged(object sender, EventArgs e)
    {
        myMultiWindowView.TaskbarVisibility = (TaskbarVisibilityMode)TaskbarOptionPicker.SelectedIndex;
    }

    private void StoreModeToggleSwitch_Toggled(object sender, ToggledEventArgs e)
    {
        SettingsManager.WriteSetting("StoreModeOverride", e.Value.ToString());
    }

    private void ResetStoreModeButton_Clicked(object sender, EventArgs e)
    {
        SettingsManager.WriteSetting("StoreModeOverride", "disable");

    }

    private async void ShowCMTPopupButton_Clicked(object sender, EventArgs e)
    {
        await this.ShowPopupAsync(new Label
        {
            Text = "This is a very important message!"
        }, new PopupOptions
        {
            CanBeDismissedByTappingOutsideOfPopup = true,
            Shape = new RoundRectangle
            {
                CornerRadius = new CornerRadius(20, 20, 20, 20),
                StrokeThickness = 2,
                Stroke = Colors.LightGray
            }
        });
    }

    bool isNavPaneVisible = true;

    private void ToggleNavPaneButton_Clicked(object sender, EventArgs e)
    {
        if (isNavPaneVisible)
        {
            AppShell.instance?.HideNavView();
        }
        else
        {
            AppShell.instance?.ShowNavView();
        }
        isNavPaneVisible = !isNavPaneVisible;
    }

    private async void RenderContentButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            var view = XAMLFixer.FixXamlAndGenerateView(XAMLInputEditor.Text);
            ResultContentView.Content = view;
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Error", $"Failed to render XAML: {ex}", "OK");
        }
    }

    private async void RenderMarkdownButton_Clicked(object sender, EventArgs e)
    {
        try
        {
            var view = Markdown2XAML.Convert(XAMLInputEditor.Text);
            ResultContentView.Content = view;
        }
        catch (Exception ex)
        {
            await DisplayAlertAsync("Error", $"Failed to render XAML: {ex}", "OK");
        }
    }
    

    private async void ShowModelPageButton_Clicked(object sender, EventArgs e)
    {
        await Navigation.PushModalAsync(new ContentPage { Content = new VerticalStackLayout { Children = { new Label { Text = "This is a modal page." }, new Button { Text = "Pop", Command = new Command(async () => await Navigation.PopModalAsync()) } }, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center } });
    }

    private int windowCount = 0;




    #endregion

    #region network isolation test

    private async void NetworkInternetTestButton_Clicked(object sender, EventArgs e)
    {
        await RunNetworkTestAsync("Internet access", async () =>
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var response = await client.GetAsync("https://example.com/", HttpCompletionOption.ResponseHeadersRead);
            return $"HTTPS request returned {(int)response.StatusCode} ({response.StatusCode}).";
        });
    }

    private async void NetworkServerTestButton_Clicked(object sender, EventArgs e)
    {
        await StartNetworkTestServerAsync(loopback: false);
    }

    private async void NetworkLoopbackTestButton_Clicked(object sender, EventArgs e)
    {
        await StartNetworkTestServerAsync(loopback: true);
    }

    private async void StopNetworkServerButton_Clicked(object sender, EventArgs e)
    {
        await StopNetworkTestServerAsync();
    }

    private async Task RunNetworkTestAsync(string name, Func<Task<string>> test)
    {
        NetworkInternetTestButton.IsEnabled = false;
        NetworkTestResultLabel.Text = $"{name} test is running...";
        try
        {
            NetworkTestResultLabel.Text = $"{name}: {await test()}";
        }
        catch (Exception ex)
        {
            Log(ex, $"run the {name} network isolation test", this);
            NetworkTestResultLabel.Text = $"{name} failed: {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            NetworkInternetTestButton.IsEnabled = true;
        }
    }

    private async Task StartNetworkTestServerAsync(bool loopback)
    {
        try
        {
            await StopNetworkTestServerAsync();
            var address = loopback ? IPAddress.Loopback : await GetLocalIpv4AddressAsync()
                ?? throw new InvalidOperationException("No local IPv4 address is available for the Web server test.");
            var port = loopback ? 23456 : 23457;
            var listenUri = new Uri($"http://{address}:{port}");
            var server = new IntegratedApiServer();
            try
            {
                await server.StartAsync(
                    new IntegratedApiServerOptions
                    {
                        ListenUri = listenUri,
                    });
            }
            catch
            {
                await server.DisposeAsync();
                throw;
            }
            networkTestServer = server;
            NetworkServerTestButton.IsEnabled = false;
            NetworkLoopbackTestButton.IsEnabled = false;
            StopNetworkServerButton.IsEnabled = true;
            NetworkTestResultLabel.Text = $"Web server is listening at {listenUri}/health. Test it from the AppContainer, then stop it here.";
        }
        catch (Exception ex)
        {
            Log(ex, "start the network isolation test server", this);
            NetworkTestResultLabel.Text = $"Web server failed to start: {ex.GetType().Name}: {ex.Message}";
            NetworkServerTestButton.IsEnabled = true;
            NetworkLoopbackTestButton.IsEnabled = true;
        }
    }

    private async Task StopNetworkTestServerAsync()
    {
        var server = networkTestServer;
        networkTestServer = null;
        StopNetworkServerButton.IsEnabled = false;
        if (server is not null)
            await server.DisposeAsync();
        NetworkServerTestButton.IsEnabled = true;
        NetworkLoopbackTestButton.IsEnabled = true;
        if (server is not null)
            NetworkTestResultLabel.Text = "Web server stopped.";
    }

    private static async Task<IPAddress?> GetLocalIpv4AddressAsync()
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(Dns.GetHostName());
            return addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        }
        catch
        {
            return null;
        }
    }

    #endregion




}
