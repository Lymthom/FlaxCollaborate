using System;

namespace FlaxCollaborate.Protocol
{
    public static class ProtocolConstants
    {
        public const int ProtocolVersion = 2;
        public const int MaxPacketBytes = 64 * 1024 * 1024;
    }

    public struct NetVec3
    {
        public double X;
        public double Y;
        public double Z;

        public NetVec3(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public struct NetFloat3
    {
        public float X;
        public float Y;
        public float Z;

        public NetFloat3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public struct NetQuat
    {
        public float X;
        public float Y;
        public float Z;
        public float W;

        public NetQuat(float x, float y, float z, float w)
        {
            X = x;
            Y = y;
            Z = z;
            W = w;
        }
    }

    public struct NetTransform
    {
        public NetVec3 Translation;
        public NetQuat Orientation;
        public NetFloat3 Scale;

        public NetTransform(NetVec3 t, NetQuat o, NetFloat3 s)
        {
            Translation = t;
            Orientation = o;
            Scale = s;
        }
    }

    public struct NetColor
    {
        public float R;
        public float G;
        public float B;
        public float A;

        public NetColor(float r, float g, float b, float a = 1f)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }
    }

    public enum UserActivityStatus : byte
    {
        Editing = 0,
        Playing = 1,
        Idle = 2
    }

    public enum ScriptDraftState : byte
    {
        Synced = 0,
        Modified = 1,
        Added = 2,
        Deleted = 3,
        Outdated = 4,
        Conflict = 5
    }
}
