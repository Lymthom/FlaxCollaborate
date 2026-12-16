using System;
using System.Collections.Generic;
using FlaxEditor;
using FlaxEngine;
using FlaxEngine.GUI;

namespace FlaxCollaborate.Presence
{
    /// <summary>
    /// Describes a remote peer edit-lock badge to display above an actor in the viewport.
    /// </summary>
    public readonly struct LockedActorTag
    {
        public readonly Guid ActorId;
        public readonly string Username;
        public readonly Color Color;

        public LockedActorTag(Guid actorId, string username, Color color)
        {
            ActorId = actorId;
            Username = username;
            Color = color;
        }
    }

    /// <summary>
    /// Non-interactive viewport overlay that renders floating username badges above remote peer cameras
    /// and "Locked: &lt;User&gt;" badges above actors edit-locked by remote peers.
    /// </summary>
    public sealed class ViewportPresenceOverlay : Control
    {
        private const float CameraTagVerticalOffset = 35.0f;
        private const float ActorTagVerticalOffset = 25.0f;
        private const float ActorFallbackVerticalOffset = 50.0f;
        private const float PillPadX = 8.0f;
        private const float PillPadY = 3.0f;

        private readonly List<PeerCameraLabel> _peerLabels = new List<PeerCameraLabel>();
        private readonly List<LockedActorTag> _lockedActorTags = new List<LockedActorTag>();

        private PeerCameraRenderer _cameraRenderer;
        private Action<List<LockedActorTag>> _lockedActorsProvider;

        /// <summary>
        /// Initializes a new instance of <see cref="ViewportPresenceOverlay"/>.
        /// </summary>
        public ViewportPresenceOverlay()
        {
            AnchorPreset = AnchorPresets.StretchAll;
            Enabled = false;
            BackgroundColor = Color.Transparent;
        }

        /// <summary>
        /// Configures the peer camera renderer and optional locked-actor provider for this overlay.
        /// </summary>
        public void Configure(PeerCameraRenderer cameraRenderer, Action<List<LockedActorTag>> lockedActorsProvider = null)
        {
            _cameraRenderer = cameraRenderer;
            _lockedActorsProvider = lockedActorsProvider;
        }

        /// <summary>
        /// Updates the delegate used to populate locked-actor badges each frame.
        /// </summary>
        public void SetLockedActorsProvider(Action<List<LockedActorTag>> lockedActorsProvider)
        {
            _lockedActorsProvider = lockedActorsProvider;
        }

        /// <summary>
        /// Attaches this overlay to the main editor viewport GUI.
        /// </summary>
        public void Attach()
        {
            var viewport = Editor.Instance?.Windows?.EditWin?.Viewport;
            if (viewport == null)
                return;

            if (Parent != viewport)
            {
                Parent = viewport;
            }
            AnchorPreset = AnchorPresets.StretchAll;
        }

        /// <summary>
        /// Detaches this overlay from its parent control.
        /// </summary>
        public void Detach()
        {
            if (Parent != null)
            {
                Parent = null;
            }
        }

        /// <inheritdoc />
        public override bool ContainsPoint(ref Float2 location, bool precise = false) => false;

        /// <inheritdoc />
        public override void Draw()
        {
            base.Draw();

            var viewport = Editor.Instance?.Windows?.EditWin?.Viewport;
            if (viewport == null || viewport.Task == null)
                return;

            var font = Style.Current?.FontSmall;
            if (font == null)
                return;

            if (_cameraRenderer != null)
            {
                _cameraRenderer.GetActivePeerLabels(_peerLabels);
                for (int i = 0; i < _peerLabels.Count; i++)
                {
                    var peer = _peerLabels[i];
                    if (string.IsNullOrEmpty(peer.Username))
                        continue;

                    Vector3 worldPos = peer.Position + Vector3.Up * CameraTagVerticalOffset;
                    DrawWorldTag(viewport, font, worldPos, peer.Username, peer.Color);
                }
            }

            if (_lockedActorsProvider != null)
            {
                _lockedActorTags.Clear();
                _lockedActorsProvider(_lockedActorTags);

                for (int i = 0; i < _lockedActorTags.Count; i++)
                {
                    var tag = _lockedActorTags[i];
                    Guid actorId = tag.ActorId;
                    if (actorId == Guid.Empty || string.IsNullOrEmpty(tag.Username))
                        continue;

                    var actor = FlaxEngine.Object.Find<Actor>(ref actorId);
                    if (actor == null || !actor.IsActiveInHierarchy)
                        continue;

                    Vector3 worldPos = GetActorLabelWorldPosition(actor);
                    DrawWorldTag(viewport, font, worldPos, "Locked: " + tag.Username, tag.Color);
                }
            }
        }

        private static Vector3 GetActorLabelWorldPosition(Actor actor)
        {
            BoundingBox box = actor.BoundingBox;
            Vector3 pos = actor.Position;
            if (box.Size.LengthSquared > 0.01f)
            {
                return new Vector3(pos.X, box.Maximum.Y + ActorTagVerticalOffset, pos.Z);
            }
            return pos + Vector3.Up * ActorFallbackVerticalOffset;
        }

        private static void DrawWorldTag(FlaxEditor.Viewport.EditorViewport viewport, Font font, Vector3 worldPos, string text, Color accentColor)
        {
            if (Vector3.Dot(worldPos - viewport.ViewPosition, viewport.ViewDirection) <= 0.0f)
                return;

            var view = viewport.Task.View;
            Vector3 localPos = worldPos - view.Origin;
            Matrix.Multiply(ref view.View, ref view.NonJitteredProjection, out Matrix vp);
            var vpRect = new FlaxEngine.Viewport(0, 0, viewport.Width, viewport.Height);
            vpRect.Project(ref localPos, ref vp, out Vector3 screenPos);

            if (screenPos.X < -200.0f || screenPos.X > viewport.Width + 200.0f ||
                screenPos.Y < -100.0f || screenPos.Y > viewport.Height + 100.0f)
                return;

            Float2 textSize = font.MeasureText(text);
            float width = textSize.X + PillPadX * 2.0f;
            float height = textSize.Y + PillPadY * 2.0f;
            var rect = new Rectangle(screenPos.X - width * 0.5f, screenPos.Y - height, width, height);

            var bgColor = new Color(0.08f, 0.08f, 0.10f, 0.82f);
            var borderColor = new Color(accentColor.R, accentColor.G, accentColor.B, 0.95f);

            Render2D.FillRectangle(rect, bgColor);
            Render2D.DrawRectangle(rect, borderColor, 1.5f);

            var textRect = new Rectangle(rect.X + PillPadX, rect.Y + PillPadY, textSize.X, textSize.Y);
            Render2D.DrawText(font, text, textRect, Color.White, TextAlignment.Center, TextAlignment.Center);
        }
    }
}
