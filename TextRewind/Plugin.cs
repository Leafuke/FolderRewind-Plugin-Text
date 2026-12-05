using FolderRewind.Plugin.Abstractions;

namespace TextRewind;

public sealed class Plugin : IFolderRewindPlugin
{
    internal const string Identity = "com.folderrewind.textrewind";
    internal static readonly PluginId Id = new(Identity);

    public ValueTask<PluginActivationResult> ActivateAsync(IPluginActivationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.PluginId != Id) throw new InvalidOperationException("Unexpected TextRewind plugin identity.");
        var bundle = new ContentBundle();
        context.RegisterCapability<IPluginCapability>(bundle);
        context.RegisterCapability<IPluginCapability>(new TextProvider());
        return ValueTask.FromResult(PluginActivationResult.Empty);
    }

    public ValueTask DeactivateAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
