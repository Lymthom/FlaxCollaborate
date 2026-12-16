using Flax.Build;

public class FlaxCollaborateEditorTarget : GameProjectEditorTarget
{
    /// <inheritdoc />
    public override void Init()
    {
        base.Init();
        Modules.Add("FlaxCollaborateEditor");
    }
}
