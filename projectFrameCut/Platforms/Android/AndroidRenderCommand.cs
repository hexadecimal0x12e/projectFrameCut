using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Diagnostics;
using projectFrameCut.Services;
using System.Globalization;

namespace projectFrameCut.Platforms.Android;

internal static class AndroidRenderCommand
{
    internal static string[] Build(CliRenderProcessOptions options)
    {
        List<string> args =
        [
            $"--project={options.ProjectRoot}",
            $"--timelineSource={options.TimelineSource}",
            $"--projectCacheDirectory={(string.IsNullOrWhiteSpace(options.CacheRoot) ? projectFrameCut.Shared.ProjectCachePaths.Initialize(options.ProjectRoot, options.ProjectName) : options.CacheRoot)}",
            $"--output={options.OutputPath}",
            $"--output_options={options.Width},{options.Height},{options.FrameRate},{options.PixelFormat},{options.Encoder}",
            $"--target={(options.WriteToVoid ? "void" : "all")}",
            $"--userDataRoot={options.UserDataRoot}",
            "--FFmpegLibraryPath=",
            $"--temp_path={options.TempPath}",
            $"--maxParallelThreads={Math.Max(1, options.MaxParallelThreads)}",
            $"--allowWorkerOversubscription={options.AllowWorkerOversubscription}",
            $"--renderAheadFrames={options.RenderAheadFrames}",
            $"--enableMemoryBudget={options.EnableMemoryBudget}",
            $"--maxBufferedBytes={options.MaxBufferedBytes}",
            $"--enableGpuBufferPoolLimit={options.EnableGpuBufferPoolLimit}",
            $"--gpuBufferPoolMaxBytes={options.GpuBufferPoolMaxBytes}",
            $"--GCOptions={Math.Clamp(options.GcOption, 0, 2)}",
            $"--enableThreadAffinity={options.EnableThreadAffinity}",
            $"--coreAffinityOverride={string.Join(",", options.WorkerCPUCoreIndexs)}",
            $"--reuseDynamicPreviewCache={options.ReuseDynamicPreviewCache}",
            $"--incrementalRendering={options.EnableDeferredComposition}",
            $"--chunkResume={options.ChunkResume}",
            $"--jobId={options.JobId:D}",
            $"--projectName={options.ProjectName}",
            $"--background={options.Background}",
            "--preferHwAccelDecoder=false",
            $"--chunkRender={options.ChunkRender}",
            $"--chunkKeepFiles={options.ChunkKeepFiles}",
            $"--externalSourceApprovals={Convert.ToBase64String(RenderRpcSerializer.Serialize(new SetProjectExternalSourcesRequest { AllowedSources = options.AllowedExternalSources }))}",
            "--preferHwAccelEncoder=false",
        ];
        if (options.FinalVideoBitRate is long rate) args.Add($"--finalVideoBitRate={rate.ToString(CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrWhiteSpace(options.PreviewPath)) args.Add($"--preview_path={options.PreviewPath}");
        if (options.ChunkFrames is uint frames) args.Add($"--chunkFrames={frames}");
        if (options.ChunkSeconds is double seconds) args.Add($"--chunkSeconds={seconds.ToString(CultureInfo.InvariantCulture)}");
        if (options.DumpDiagData || !string.IsNullOrWhiteSpace(options.DiagReportPath))
        {
            args.Add("--dumpDiagData=true");
            var diagRoot = string.IsNullOrWhiteSpace(options.DiagReportPath)
                ? RenderDiagnostics.GetDefaultRoot(options.UserDataRoot)
                : options.DiagReportPath;
            args.Add($"--diagReportPath={diagRoot}");
        }
        return args.ToArray();
    }
}
