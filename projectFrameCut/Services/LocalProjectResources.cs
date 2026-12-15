using projectFrameCut.Editing;

namespace projectFrameCut.Services;

/// <summary>Gives the resource page access to this device's global library without an open project.</summary>
internal static class LocalProjectResources
{
    private static readonly Lazy<EditingClient> Client = new(() =>
        new EditingServerHost(userDataRoot: MauiProgram.DataPath).ConnectGui("local-project-resources"),
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static EditingClient Editing => Client.Value;
}
