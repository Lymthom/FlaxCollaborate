using System;
using FlaxEditor;
using FlaxEngine;

namespace FlaxCollaborate.Presence
{
    /// <summary>
    /// Controls teleporting to and smoothly following a remote peer's editor camera.
    /// Automatically cancels follow mode when the local user clicks or orbits in the viewport.
    /// </summary>
    public sealed class CameraFollowController
    {
        private const float FollowLerpSpeed = 12.0f;

        private readonly PeerCameraRenderer _cameraRenderer;

        /// <summary>
        /// Gets the user ID currently being followed, or <c>null</c> if not following anyone.
        /// </summary>
        public int? FollowingUserId { get; private set; }

        /// <summary>
        /// Raised when <see cref="FollowingUserId"/> changes.
        /// </summary>
        public event Action<int?> FollowingChanged;

        /// <summary>
        /// Initializes a new instance of <see cref="CameraFollowController"/>.
        /// </summary>
        public CameraFollowController(PeerCameraRenderer cameraRenderer)
        {
            _cameraRenderer = cameraRenderer ?? throw new ArgumentNullException(nameof(cameraRenderer));
        }

        /// <summary>
        /// Immediately moves the local editor viewport camera to the specified remote user's current pose.
        /// </summary>
        public void TeleportToUser(int userId)
        {
            if (!_cameraRenderer.TryGetInterpolatedPose(userId, out Vector3 pos, out Quaternion rot))
                return;

            var viewport = Editor.Instance?.Windows?.EditWin?.Viewport;
            if (viewport == null)
                return;

            viewport.ViewPosition = pos;
            viewport.ViewOrientation = rot;
        }

        /// <summary>
        /// Begins smoothly following the specified remote user's editor camera.
        /// </summary>
        public void StartFollowing(int userId)
        {
            if (FollowingUserId == userId)
                return;

            FollowingUserId = userId;
            FollowingChanged?.Invoke(FollowingUserId);
        }

        /// <summary>
        /// Stops following any remote user's camera.
        /// </summary>
        public void StopFollowing()
        {
            if (!FollowingUserId.HasValue)
                return;

            FollowingUserId = null;
            FollowingChanged?.Invoke(null);
        }

        /// <summary>
        /// Updates follow camera tracking and cancels follow mode if the local user interacts with the viewport.
        /// </summary>
        public void Update(float dt)
        {
            if (!FollowingUserId.HasValue)
                return;

            var viewport = Editor.Instance?.Windows?.EditWin?.Viewport;
            if (viewport == null)
                return;

            if (IsLocalUserInteracting(viewport))
            {
                StopFollowing();
                return;
            }

            if (!_cameraRenderer.TryGetInterpolatedPose(FollowingUserId.Value, out Vector3 targetPos, out Quaternion targetRot))
                return;

            float t = dt > 0.0f ? Mathf.Clamp(dt * FollowLerpSpeed, 0.0f, 1.0f) : 1.0f;
            viewport.ViewPosition = Vector3.Lerp(viewport.ViewPosition, targetPos, t);
            viewport.ViewOrientation = PeerCameraRenderer.SlerpSafe(viewport.ViewOrientation, targetRot, t);
        }

        private static bool IsLocalUserInteracting(FlaxEditor.Viewport.EditorViewport viewport)
        {
            if (!viewport.IsMouseOver && !viewport.ContainsFocus)
                return false;

            if (Input.GetMouseButton(MouseButton.Left)
                || Input.GetMouseButton(MouseButton.Right)
                || Input.GetMouseButton(MouseButton.Middle))
            {
                return true;
            }

            if (Mathf.Abs(Input.MouseScrollDelta) > 0.001f)
                return true;

            return false;
        }
    }
}
