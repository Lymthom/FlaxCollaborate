using System;
using System.Reflection;
using FlaxCollaborate.Protocol;
using FlaxEngine;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Converts between Flax Engine math/transform/color types and network-safe protocol DTOs,
    /// and provides a cached bridge to <c>FlaxEngine.Object.Internal_ChangeID</c>.
    /// </summary>
    public static class FlaxSerializationBridge
    {
        private delegate void ChangeIdDelegate(IntPtr obj, ref Guid id);

        private static readonly ChangeIdDelegate _changeIdDelegate = CreateChangeIdDelegate();

        private static ChangeIdDelegate CreateChangeIdDelegate()
        {
            try
            {
                var method = typeof(FlaxEngine.Object).GetMethod(
                    "Internal_ChangeID",
                    BindingFlags.Static | BindingFlags.NonPublic,
                    null,
                    new[] { typeof(IntPtr), typeof(Guid).MakeByRefType() },
                    null);

                if (method == null)
                    return null;

                return (ChangeIdDelegate)Delegate.CreateDelegate(typeof(ChangeIdDelegate), method);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Attempts to assign the persistent <see cref="Guid"/> of a live <see cref="FlaxEngine.Object"/>
        /// using the engine's internal <c>Internal_ChangeID</c> entry point.
        /// </summary>
        public static bool TrySetObjectId(FlaxEngine.Object obj, Guid id)
        {
            if (obj == null || _changeIdDelegate == null || id == Guid.Empty)
                return false;

            try
            {
                IntPtr ptr = FlaxEngine.Object.GetUnmanagedPtr(obj);
                if (ptr == IntPtr.Zero)
                    return false;

                _changeIdDelegate(ptr, ref id);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static NetVec3 ToNet(Vector3 v)
        {
            return new NetVec3(v.X, v.Y, v.Z);
        }

        public static Vector3 ToFlaxVector3(NetVec3 v)
        {
#if USE_LARGE_WORLDS
            return new Vector3(v.X, v.Y, v.Z);
#else
            return new Vector3((float)v.X, (float)v.Y, (float)v.Z);
#endif
        }

        public static NetFloat3 ToNet(Float3 v)
        {
            return new NetFloat3(v.X, v.Y, v.Z);
        }

        public static Float3 ToFlaxFloat3(NetFloat3 v)
        {
            return new Float3(v.X, v.Y, v.Z);
        }

        public static NetQuat ToNet(Quaternion q)
        {
            return new NetQuat(q.X, q.Y, q.Z, q.W);
        }

        public static Quaternion ToFlaxQuaternion(NetQuat q)
        {
            return new Quaternion(q.X, q.Y, q.Z, q.W);
        }

        public static NetTransform ToNet(Transform t)
        {
            return new NetTransform(ToNet(t.Translation), ToNet(t.Orientation), ToNet(t.Scale));
        }

        public static Transform ToFlaxTransform(NetTransform t)
        {
            return new Transform(
                ToFlaxVector3(t.Translation),
                ToFlaxQuaternion(t.Orientation),
                ToFlaxFloat3(t.Scale));
        }

        public static NetColor ToNet(Color c)
        {
            return new NetColor(c.R, c.G, c.B, c.A);
        }

        public static Color ToFlaxColor(NetColor c)
        {
            return new Color(c.R, c.G, c.B, c.A);
        }
    }
}
