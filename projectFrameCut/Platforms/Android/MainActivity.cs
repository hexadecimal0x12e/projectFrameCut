using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.View;
using Android.Runtime;
using projectFrameCut.Setting.SettingManager;
using System;

namespace projectFrameCut.Platforms.Android
{
    [Activity(
        Theme = "@style/Maui.SplashTheme",
        MainLauncher = true,
        ResizeableActivity = true,
        LaunchMode = LaunchMode.Multiple,
        ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density,
        Name = "com.hexadecimal0x12e.projectFrameCut.MainActivity",
        Label = "projectFrameCut"
        )]
    [IntentFilter([Intent.ActionView],
        Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
        DataScheme = "pjfc")]
    [IntentFilter([Intent.ActionView],
        Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
        DataScheme = "pjfcAndroid")]
    [IntentFilter([Intent.ActionView],
        Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
        DataScheme = "https",
        DataHost = "pjfc.hexadecimal0x12e.com",
        DataPath = "/launch")]
    [IntentFilter([Intent.ActionView],
        Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
        DataScheme = "https",
        DataHost = "pjfc.wonderhoy.xyz",
        DataPath = "/launch")]
    public class MainActivity : MauiAppCompatActivity
    {
        internal event EventHandler? FormEnvironmentChanged;

        public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
        {
            base.OnConfigurationChanged(newConfig);
            FormEnvironmentChanged?.Invoke(this, EventArgs.Empty);
        }

        public override void OnWindowFocusChanged(bool hasFocus)
        {
            base.OnWindowFocusChanged(hasFocus);
            // 键盘收起、切后台回来等场景系统会把导航栏放回来，这里按当前状态重新应用
            if (hasFocus) ApplyNavigationBarVisibility(_navigationBarHidden);
            FormEnvironmentChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);

            ApplyNavigationBarVisibility(_navigationBarHidden);
        }

        // 页面通过这里控制底部导航栏：项目页面隐藏（沉浸），其它页面显示
        internal static void SetNavigationBarHidden(bool hidden)
        {
            if (Microsoft.Maui.ApplicationModel.Platform.CurrentActivity is MainActivity activity)
                activity.ApplyNavigationBarVisibility(hidden);
        }

        private bool _navigationBarHidden;

        // 隐藏时内容自动占满整屏（从底部上滑可临时呼出）；显示时恢复系统默认布局。
        // 顶部状态栏两种情况下都保持原样。
        private void ApplyNavigationBarVisibility(bool hidden)
        {
            try
            {
                if (Window?.DecorView is null) return;

                _navigationBarHidden = hidden;
                var controller = WindowCompat.GetInsetsController(Window, Window.DecorView);
                if (controller is null) return;

                // 底部是深色界面，导航栏使用浅色按键/手势条
                controller.AppearanceLightNavigationBars = false;
                controller.SystemBarsBehavior = WindowInsetsControllerCompat.BehaviorShowTransientBarsBySwipe;

                if (hidden)
                {
                    // 透明导航栏 + 无对比度遮罩，临时呼出时浮在内容上而不是压出一条黑边
                    Window.SetNavigationBarColor(global::Android.Graphics.Color.Transparent);
                    controller.Hide(WindowInsetsCompat.Type.NavigationBars());
                }
                else
                {
                    // 恢复原来的导航栏外观（黑色背景 + 浅色按键）
                    Window.SetNavigationBarColor(global::Android.Graphics.Color.White);
                    controller.Show(WindowInsetsCompat.Type.NavigationBars());
                }
            }
            catch
            {
                // ignore on older platforms
            }
        }

        /// <summary>
        /// 底部系统导航栏（手势条）占用的高度（DIP）。
        /// 页面底部栏需要自己加上这段 padding，避免内容被手势条压住。
        /// </summary>
        internal static double GetNavigationBarInset()
        {
            try
            {
                var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;
                var decorView = activity?.Window?.DecorView;
                if (decorView is null) return 0;

                var insets = ViewCompat.GetRootWindowInsets(decorView);
                if (insets is null) return 0;
                // 导航栏已经被隐藏时不再预留空间
                if (!insets.IsVisible(WindowInsetsCompat.Type.NavigationBars())) return 0;

                var navBar = insets.GetInsets(WindowInsetsCompat.Type.NavigationBars());
                var density = activity!.Resources?.DisplayMetrics?.Density ?? 1f;
                return density > 0 ? navBar.Bottom / density : 0;
            }
            catch
            {
                return 0;
            }
        }

        protected override void OnDestroy()
        {
            base.OnDestroy();

            // Best-effort flush settings on activity destroy. Block briefly to increase chance of persistence.
            try
            {
                Log("OnDestroy() is called. Calling OnClosing() for plugins...");
                var flushTask = SettingsManager.FlushAndStopAsync();
                // Wait up to 2 seconds for flush to complete to avoid long ANR.
                flushTask.Wait(TimeSpan.FromSeconds(2));
                try
                {
                    foreach (var item in Render.Plugin.PluginManager.LoadedPlugins)
                    {
                        try
                        {
                            item.Value.OnClosing();
                        }
                        catch { }
                    }
                }
                catch { }
            }
            catch
            {
                // ignore errors during shutdown
            }
        }

        protected override void OnResume()
        {
            base.OnResume();

            // MAUI/主题切换可能重置系统栏状态，恢复时按当前页面要求重新应用一次
            ApplyNavigationBarVisibility(_navigationBarHidden);

            Platform.OnResume(this);
            FormEnvironmentChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnNewIntent(Intent intent)
        {
            base.OnNewIntent(intent);

            Platform.OnNewIntent(intent);
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
        {
            if (!AndroidFilePayloadProvider.HandleActivityResult(requestCode, resultCode, data))
                base.OnActivityResult(requestCode, resultCode, data);
        }
    }
}
