using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using projectFrameCut.Shared;

namespace projectFrameCut;

public static class HeadlessProgram
{
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault()?.Equals("gui", StringComparison.OrdinalIgnoreCase) == true)
        {
            Console.Error.WriteLine("ERROR: 'gui' command is not available in headless client.");
            return 65535;
        }
        try
        {
            if (args.Contains("--quiet"))
            {
                Console.SetOut(new NullTextWriter());
                Console.SetError(new NullTextWriter());
            }
            else if (args.Contains("--consoleLog"))
            {
                MyLoggerExtensions.OnLog += (msg, level) =>
                {
                    Console.WriteLine($"[{level}] {msg}");
                };
            }
            if (args.Contains("--logDiagnostic"))
            {
                MyLoggerExtensions.LoggingDiagnosticInfo = true;
            }

            Console.WriteLine($"{MauiProgram.AssemblyName} {Assembly.GetExecutingAssembly().GetName().Version} {MauiProgram.ProgramConfig}@{MauiProgram.ProgramCommit}");
            Console.WriteLine($"Copyright (c) hexadecimal0x12e 2025-2026.");
            MauiProgram.InitializeHeadless(args);
            return CLIProgram.CLIMain(args);
        }
        catch (Exception ex)
        {
            Log(ex, "initialize headless client");
            Console.Error.WriteLine($"Headless client failed: {ex}");
            return 1;
        }
    }
    private class NullTextWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) { }
        public override void Write(string? value) { }
        public override void WriteLine(string? value) { }
    }
}
