using System;
using System.Collections.Generic;
using FlaxEditor;
using FlaxEngine;

namespace FlaxCollaborate.Presence
{
    /// <summary>
    /// Snapshot of a remote peer's interpolated camera pose for UI overlay rendering.
    /// </summary>
    public readonly struct PeerCameraLabel
    {
        public readonly int UserId;
        public readonly string Username;
        public readonly Color Color;
        public readonly Vector3 Position;

        public PeerCameraLabel(int userId, string username, Color color, Vector3 position)
        {
            UserId = userId;
            Username = username;
            Color = color;
            Position = position;
        }
    }

    /// <summary>
    /// Renders remote peer editor cameras in the viewport, smoothly interpolates their poses,
    /// and emits throttled (~20 Hz) local camera pose updates when the local viewport moves.
    /// </summary>
    public sealed class PeerCameraRenderer : IDisposable
    {
        private const float SendIntervalSeconds = 1.0f / 20.0f;
        private const float PositionEpsilonSq = 0.0001f;
        private const float RotationDotThreshold = 0.99999f;
        private const float InterpolationSpeed = 15.0f;
        private static readonly Quaternion CameraModelRotationOffset = Quaternion.RotationY(-90.0f * Mathf.DegreesToRadians);

        private sealed class PeerCameraState
        {
            public int UserId;
            public string Username;
            public Color Color;
            public Vector3 CurrentPosition;
            public Quaternion CurrentRotation;
            public Vector3 TargetPosition;
            public Quaternion TargetRotation;
            public bool HasPose;
            public Matrix WorldMatrix;
            public MaterialInstance Material;
        }

        private readonly Dictionary<int, PeerCameraState> _peers = new Dictionary<int, PeerCameraState>();
        private Model _cameraModel;
        private Material _cameraMaterial;
        private bool _attached;

        private Vector3 _lastSentPosition;
        private Quaternion _lastSentRotation = Quaternion.Identity;
        private bool _hasSentInitialPose;
        private float _timeSinceLastSend;

        /// <summary>
        /// Raised at most ~20 times per second when the local editor viewport camera moves.
        /// </summary>
        public event Action<Vector3, Quaternion> LocalCameraMoved;

        /// <summary>
        /// Loads shared camera assets and attaches the draw call handler to the editor viewport.
        /// </summary>
        public void Initialize()
        {
            if (_cameraModel == null)
                _cameraModel = Content.LoadAsyncInternal<Model>("Editor/Camera/O_Camera");
            if (_cameraMaterial == null)
                _cameraMaterial = Content.LoadAsyncInternal<Material>("Engine/SingleColorMaterial");

            var task = Editor.Instance?.Windows?.EditWin?.Viewport?.Task;
            if (task != null && !_attached)
            {
                task.CollectDrawCalls += OnCollectDrawCalls;
                _attached = true;
            }
        }

        /// <summary>
        /// Adds or updates metadata for a remote peer.
        /// </summary>
        public void AddOrUpdatePeer(int userId, string username, Color color)
        {
            if (!_peers.TryGetValue(userId, out var state))
            {
                state = new PeerCameraState
                {
                    UserId = userId,
                    Username = username ?? string.Empty,
                    Color = color,
                    CurrentRotation = Quaternion.Identity,
                    TargetRotation = Quaternion.Identity,
                    WorldMatrix = Matrix.Identity
                };
                _peers[userId] = state;
            }
            else
            {
                state.Username = username ?? string.Empty;
                state.Color = color;
            }

            EnsurePeerMaterial(state);
        }

        /// <summary>
        /// Updates the target camera pose for a remote peer.
        /// </summary>
        public void UpdateRemoteCamera(int userId, Vector3 position, Quaternion rotation)
        {
            if (!_peers.TryGetValue(userId, out var state))
                return;

            if (rotation.LengthSquared < 0.0001f)
                return;

            rotation.Normalize();
            state.TargetPosition = position;
            state.TargetRotation = rotation;

            if (!state.HasPose)
            {
                state.CurrentPosition = position;
                state.CurrentRotation = rotation;
                state.HasPose = true;
                UpdateWorldMatrix(state);
            }
        }

        /// <summary>
        /// Removes a remote peer and destroys its virtual material instance.
        /// </summary>
        public void RemovePeer(int userId)
        {
            if (!_peers.TryGetValue(userId, out var state))
                return;

            _peers.Remove(userId);
            if (state.Material != null)
            {
                FlaxEngine.Object.Destroy(ref state.Material);
            }
        }

        /// <summary>
        /// Removes all remote peers and resets local camera send state.
        /// </summary>
        public void ClearPeers()
        {
            foreach (var kvp in _peers)
            {
                var mat = kvp.Value.Material;
                if (mat != null)
                    FlaxEngine.Object.Destroy(ref mat);
            }
            _peers.Clear();
            _hasSentInitialPose = false;
            _timeSinceLastSend = 0.0f;
        }

        /// <summary>
        /// Attempts to retrieve the current smoothly interpolated pose for a remote peer.
        /// </summary>
        public bool TryGetInterpolatedPose(int userId, out Vector3 pos, out Quaternion rot)
        {
            if (_peers.TryGetValue(userId, out var state) && state.HasPose)
            {
                pos = state.CurrentPosition;
                rot = state.CurrentRotation;
                return true;
            }

            pos = Vector3.Zero;
            rot = Quaternion.Identity;
            return false;
        }

        /// <summary>
        /// Populates <paramref name="results"/> with active remote peer camera labels for overlay rendering.
        /// </summary>
        public void GetActivePeerLabels(List<PeerCameraLabel> results)
        {
            results.Clear();
            foreach (var kvp in _peers)
            {
                var state = kvp.Value;
                if (!state.HasPose)
                    continue;

                results.Add(new PeerCameraLabel(state.UserId, state.Username, state.Color, state.CurrentPosition));
            }
        }

        /// <summary>
        /// Advances remote camera interpolation and checks for throttled local camera movement.
        /// </summary>
        public void Update(float dt, bool sendLocalPose = true)
        {
            if (dt > 0.0f)
            {
                float t = Mathf.Clamp(dt * InterpolationSpeed, 0.0f, 1.0f);
                foreach (var kvp in _peers)
                {
                    var state = kvp.Value;
                    if (!state.HasPose)
                        continue;

                    state.CurrentPosition = Vector3.Lerp(state.CurrentPosition, state.TargetPosition, t);
                    state.CurrentRotation = SlerpSafe(state.CurrentRotation, state.TargetRotation, t);
                    UpdateWorldMatrix(state);
                }
            }

            if (sendLocalPose)
                UpdateLocalCameraBroadcast(dt);
        }

        /// <summary>
        /// Resets local camera broadcast tracking so the next connected frame emits the current pose.
        /// </summary>
        public void ResetLocalPoseBroadcast()
        {
            _hasSentInitialPose = false;
            _timeSinceLastSend = SendIntervalSeconds;
        }

        internal static Quaternion SlerpSafe(Quaternion start, Quaternion end, float t)
        {
            bool startValid = start.LengthSquared >= 0.0001f;
            bool endValid = end.LengthSquared >= 0.0001f;
            if (!startValid && !endValid)
                return Quaternion.Identity;
            if (!startValid)
            {
                end.Normalize();
                return end;
            }
            if (!endValid)
            {
                start.Normalize();
                return start;
            }

            start.Normalize();
            end.Normalize();

            float dot = Quaternion.Dot(start, end);
            if (dot < 0.0f)
            {
                end = new Quaternion(-end.X, -end.Y, -end.Z, -end.W);
                dot = -dot;
            }

            t = Mathf.Clamp(t, 0.0f, 1.0f);
            if (dot > 0.9999f)
            {
                var nlerp = new Quaternion(
                    start.X + t * (end.X - start.X),
                    start.Y + t * (end.Y - start.Y),
                    start.Z + t * (end.Z - start.Z),
                    start.W + t * (end.W - start.W));
                nlerp.Normalize();
                return nlerp;
            }

            float theta = Mathf.Acos(Mathf.Clamp(dot, 0.0f, 1.0f));
            float sinTheta = Mathf.Sin(theta);
            float w0 = Mathf.Sin((1.0f - t) * theta) / sinTheta;
            float w1 = Mathf.Sin(t * theta) / sinTheta;
            var result = new Quaternion(
                w0 * start.X + w1 * end.X,
                w0 * start.Y + w1 * end.Y,
                w0 * start.Z + w1 * end.Z,
                w0 * start.W + w1 * end.W);
            result.Normalize();
            return result;
        }

        /// <summary>
        /// Detaches the draw call handler and destroys per-peer virtual materials.
        /// Shared engine assets are nulled without calling <see cref="FlaxEngine.Object.Destroy"/>.
        /// </summary>
        public void Dispose()
        {
            var task = Editor.Instance?.Windows?.EditWin?.Viewport?.Task;
            if (task != null && _attached)
            {
                task.CollectDrawCalls -= OnCollectDrawCalls;
                _attached = false;
            }

            ClearPeers();

            // CRITICAL: Never destroy shared engine/editor assets (_cameraModel, _cameraMaterial).
            _cameraModel = null;
            _cameraMaterial = null;
        }

        private void UpdateLocalCameraBroadcast(float dt)
        {
            var viewport = Editor.Instance?.Windows?.EditWin?.Viewport;
            if (viewport == null)
                return;

            _timeSinceLastSend += dt;
            if (_timeSinceLastSend < SendIntervalSeconds)
                return;

            Vector3 currentPos = viewport.ViewPosition;
            Quaternion currentRot = viewport.ViewOrientation;

            bool moved = !_hasSentInitialPose
                || Vector3.DistanceSquared(ref currentPos, ref _lastSentPosition) > PositionEpsilonSq
                || Mathf.Abs(Quaternion.Dot(currentRot, _lastSentRotation)) < RotationDotThreshold;

            if (!moved)
                return;

            _timeSinceLastSend = 0.0f;
            _lastSentPosition = currentPos;
            _lastSentRotation = currentRot;
            _hasSentInitialPose = true;

            LocalCameraMoved?.Invoke(currentPos, currentRot);
        }

        private void EnsurePeerMaterial(PeerCameraState state)
        {
            if (_cameraMaterial == null || !_cameraMaterial.IsLoaded)
                return;

            if (state.Material == null)
                state.Material = _cameraMaterial.CreateVirtualInstance();

            state.Material.SetParameterValue("Color", state.Color);
        }

        private static void UpdateWorldMatrix(PeerCameraState state)
        {
            Float3 scale = Float3.One;
            Float3 pos = state.CurrentPosition;
            Quaternion rot = state.CurrentRotation;
            if (rot.LengthSquared < 0.0001f)
                rot = Quaternion.Identity;
            else
                rot.Normalize();
            Quaternion renderRot = rot * CameraModelRotationOffset;
            Matrix.Transformation(ref scale, ref renderRot, ref pos, out state.WorldMatrix);
        }

        private void OnCollectDrawCalls(ref RenderContext renderContext)
        {
            if (renderContext.View.Pass == DrawPass.Depth)
                return;

            if (_cameraModel == null || !_cameraModel.IsLoaded)
                return;

            var lods = _cameraModel.LODs;
            if (lods == null || lods.Length == 0 || lods[0].Meshes == null || lods[0].Meshes.Length == 0)
                return;

            var mesh = lods[0].Meshes[0];

            foreach (var kvp in _peers)
            {
                var state = kvp.Value;
                if (!state.HasPose)
                    continue;

                if (state.Material == null)
                    EnsurePeerMaterial(state);

                if (state.Material == null || !state.Material.IsLoaded)
                    continue;

                mesh.Draw(ref renderContext, state.Material, ref state.WorldMatrix, StaticFlags.None, false);
            }
        }
    }
}
