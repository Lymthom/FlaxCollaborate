using Flax.Build;
using Flax.Build.NativeCpp;

public class FlaxCollaborateEditor : GameEditorModule
{
    /// <inheritdoc />
    public override void Init()
    {
        base.Init();
        BuildNativeCode = false;
    }

    /// <inheritdoc />
    public override void Setup(BuildOptions options)
    {
        base.Setup(options);
        options.ScriptingAPI.IgnoreMissingDocumentationWarnings = true;
        options.ScriptingAPI.SystemReferences.Add("System.Net.Sockets");
        options.ScriptingAPI.SystemReferences.Add("System.Net.NameResolution");
        options.ScriptingAPI.SystemReferences.Add("System.Security.Cryptography");
        options.ScriptingAPI.SystemReferences.Add("System.IO.FileSystem.Watcher");
        options.ScriptingAPI.SystemReferences.Add("System.Text.Json");
        options.ScriptingAPI.SystemReferences.Add("System.Text.Encoding.Extensions");
    }
}
