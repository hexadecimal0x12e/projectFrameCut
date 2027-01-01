namespace projectFrameCut.ApplicationAPIBase.Workspace.Modules;

public sealed class ResourceModule : WorkspaceModuleBase, IWorkspaceModuleDependencies
{
    public const string ModuleId = "resources.core";
    public override string Id => ModuleId;
    public IReadOnlyCollection<Type> Dependencies { get; } = [typeof(ProjectModule)];
    public event EventHandler? Changed;

    public void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
