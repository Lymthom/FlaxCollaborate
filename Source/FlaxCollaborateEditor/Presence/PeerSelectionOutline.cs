using System;
using System.Collections.Generic;
using FlaxEditor;
using FlaxEditor.Gizmo;
using FlaxEditor.SceneGraph;
using FlaxEngine;

namespace FlaxCollaborate.Presence
{
    /// <summary>
    /// Renders a colored selection outline around actors selected by a remote peer.
    /// </summary>
    public sealed class PeerSelectionOutline : SelectionOutline
    {
        private static readonly List<SceneGraphNode> EmptySelection = new List<SceneGraphNode>();

        private Func<IReadOnlyList<Guid>> _actorIdsGetter;

        /// <summary>
        /// Creates and configures a new <see cref="PeerSelectionOutline"/> instance.
        /// Immediately disables <see cref="SelectionOutline.UseEditorOptions"/> so it does not
        /// subscribe to <see cref="Editor.Options"/> change events.
        /// </summary>
        public static PeerSelectionOutline Create(Color outlineColor, Func<IReadOnlyList<Guid>> actorIdsGetter)
        {
            var outline = FlaxEngine.Object.New<PeerSelectionOutline>();
            // CRITICAL: Unsubscribe from Editor.Options.OptionsChanged immediately after creation.
            outline.UseEditorOptions = false;
            outline.ShowSelectionOutline = true;
            outline.Order = -89999;
            outline.SelectionGetter = () => EmptySelection;
            outline.SelectionOutlineColor0 = outlineColor;
            outline.SelectionOutlineColor1 = outlineColor;
            outline._actorIdsGetter = actorIdsGetter;
            return outline;
        }

        /// <summary>
        /// Updates the outline color for this peer.
        /// </summary>
        public void SetColor(Color outlineColor)
        {
            SelectionOutlineColor0 = outlineColor;
            SelectionOutlineColor1 = outlineColor;
        }

        /// <summary>
        /// Updates the delegate used to query the peer's currently selected actor IDs.
        /// </summary>
        public void SetActorIdsGetter(Func<IReadOnlyList<Guid>> actorIdsGetter)
        {
            _actorIdsGetter = actorIdsGetter;
        }

        /// <summary>
        /// Attaches this outline post-process effect to the main editor viewport task.
        /// </summary>
        public void Attach()
        {
            var task = Editor.Instance?.Windows?.EditWin?.Viewport?.Task;
            if (task != null)
            {
                task.RemoveCustomPostFx(this);
                task.AddCustomPostFx(this);
            }
        }

        /// <summary>
        /// Detaches this outline post-process effect from the main editor viewport task.
        /// </summary>
        public void Detach()
        {
            var task = Editor.Instance?.Windows?.EditWin?.Viewport?.Task;
            if (task != null)
            {
                task.RemoveCustomPostFx(this);
            }
        }

        /// <summary>
        /// Safely detaches and destroys a <see cref="PeerSelectionOutline"/> instance.
        /// </summary>
        public static void DestroyOutline(ref PeerSelectionOutline outline)
        {
            if (outline == null)
                return;

            outline.UseEditorOptions = false;
            outline._actorIdsGetter = null;
            outline.Detach();
            FlaxEngine.Object.Destroy(ref outline);
        }

        /// <inheritdoc />
        public override bool CanRender()
        {
            return HasDataReady && ShowSelectionOutline && _actorIdsGetter != null && _actorIdsGetter().Count > 0;
        }

        /// <inheritdoc />
        protected override void DrawSelectionDepth(GPUContext context, SceneRenderTask task, GPUTexture customDepth)
        {
            if (_actors == null)
                _actors = new List<Actor>();
            else
                _actors.Clear();

            var actorIds = _actorIdsGetter?.Invoke();
            if (actorIds == null || actorIds.Count == 0)
                return;

            for (int i = 0; i < actorIds.Count; i++)
            {
                Guid actorId = actorIds[i];
                if (actorId == Guid.Empty)
                    continue;

                var actor = FlaxEngine.Object.Find<Actor>(ref actorId);
                if (actor != null && actor.IsActiveInHierarchy)
                {
                    _actors.Add(actor);
                }
            }

            if (_actors.Count > 0)
            {
                Renderer.DrawSceneDepth(context, task, customDepth, _actors);
            }
        }
    }
}
