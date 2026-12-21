using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using static projectFrameCut.Shared.Logger;
namespace projectFrameCut.Helper
{
    public static class CrashHandler
    {
        public static Process? Handler { get; private set; }
        private static readonly object _handlerLock = new();
        private static string? _handlerLaunchTarget;

        public static void BootHandler(string launchTarget, bool diag = false) =>
            BootHandler(launchTarget, "", Environment.ProcessPath ?? "", diag);

        public static void BootHandler(string launchTarget, string appUserModelId, string executablePath, bool diag = false)
        {
            if (!OperatingSystem.IsWindows()) return;
            if (string.IsNullOrWhiteSpace(launchTarget)) return;
            var helperPath = Path.Combine(AppContext.BaseDirectory, "projectFrameCut.Helper.dll");
            if (!File.Exists(helperPath))
            {
                Log($"CrashHandler: Helper not found at {helperPath}", "fatal");
                return;
            }

            lock (_handlerLock)
            {
                try
                {
                    if (Handler is not null && !Handler.HasExited)
                    {
                        if (string.Equals(_handlerLaunchTarget, launchTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        try
                        {
                            Handler.Kill(entireProcessTree: true);
                            Handler.WaitForExit(1000);
                        }
                        catch (Exception ex)
                        {
                            Log(ex, "CrashHandler: Failed to stop old crash handler process");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log(ex, "CrashHandler: Failed to inspect previous crash handler process");
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = "dotnet.exe",
                    UseShellExecute = false,
                    CreateNoWindow = !diag
                };
                startInfo.ArgumentList.Add(helperPath);
                startInfo.ArgumentList.Add("crashHandler");
                startInfo.ArgumentList.Add(Process.GetCurrentProcess().Id.ToString());
                startInfo.ArgumentList.Add(launchTarget);
                startInfo.ArgumentList.Add(appUserModelId ?? "");
                startInfo.ArgumentList.Add(executablePath ?? "");
                LogDiagnostic($"CrashHandler boot target: {launchTarget}");
                var p = Process.Start(startInfo);
                if (p is null)
                {
                    Log($"CrashHandler: Failed to start crash handler process", "fatal");
                    return;
                }

                Handler = p;
                _handlerLaunchTarget = launchTarget;

                if (!p.HasExited)
                {
                    LogDiagnostic($"CrashHandler: Crash handler started with PID {p.Id}");
                }
            }
        }

        public static void RestartClient(string launchTarget, string appUserModelId, string executablePath)
        {
            if (!string.IsNullOrWhiteSpace(appUserModelId))
            {
                var manager = (IApplicationActivationManager)new ApplicationActivationManager();
                int result = manager.ActivateApplication(appUserModelId, launchTarget, 0, out _);
                if (result < 0) System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(result);
                return;
            }

            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
                throw new InvalidOperationException("Cannot locate the GUI executable for the monitored process.");
            var startInfo = new ProcessStartInfo(executablePath) { UseShellExecute = false };
            startInfo.ArgumentList.Add(launchTarget);
            if (Process.Start(startInfo) is null)
                throw new InvalidOperationException("Cannot start the projectFrameCut GUI.");
        }

        public static void StopHandler()
        {
            lock (_handlerLock)
            {
                var handler = Handler;
                if (handler is null) return;
                try
                {
                    if (!handler.HasExited)
                    {
                        handler.Kill(entireProcessTree: true);
                        handler.WaitForExit(1000);
                    }
                }
                catch (Exception ex)
                {
                    Log(ex, "CrashHandler: Failed to stop crash handler process");
                }
                handler.Dispose();
                Handler = null;
                _handlerLaunchTarget = null;
            }
        }

        [System.Runtime.InteropServices.ComImport]
        [System.Runtime.InteropServices.Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D")]
        [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [System.Runtime.InteropServices.PreserveSig]
            int ActivateApplication(
                [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string appUserModelId,
                [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string arguments,
                uint options, out uint processId);
        }

        [System.Runtime.InteropServices.ComImport]
        [System.Runtime.InteropServices.Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
        private class ApplicationActivationManager;

        public static ProcessStartInfo CreateRebootStartInfo(string launchTarget)
        {
            if (launchTarget.StartsWith("pjfc:", StringComparison.OrdinalIgnoreCase))
            {
                return new ProcessStartInfo
                {
                    FileName = launchTarget,
                    UseShellExecute = true,
                };
            }

            return new ProcessStartInfo
            {
                FileName = "pjfc:",
                Arguments = $"\"{launchTarget}\" --fromCrashHandler --noSplash",
                UseShellExecute = true,
            };
        }
    }
}
