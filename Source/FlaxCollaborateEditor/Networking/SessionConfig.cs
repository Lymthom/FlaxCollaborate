using System;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Networking
{
    /// <summary>
    /// Configuration parameters for hosting or joining a collaborative session.
    /// </summary>
    public class SessionConfig
    {
        public string Username { get; set; } = "User";
        public NetColor Color { get; set; } = GenerateDistinctColor(0);
        public string Host { get; set; } = "127.0.0.1";
        public int Port { get; set; } = 25874;
        public string Password { get; set; } = string.Empty;
        public int HeartbeatIntervalMs { get; set; } = 5000;
        public int HeartbeatTimeoutMs { get; set; } = 15000;

        /// <summary>
        /// Generates a bright, saturated, visually distinct color from an integer seed using golden-ratio hue stepping.
        /// </summary>
        public static NetColor GenerateDistinctColor(int seed)
        {
            const double goldenRatioConjugate = 0.618033988749895;
            double raw = (Math.Abs((long)seed) + 1) * goldenRatioConjugate;
            float hue = (float)(raw - Math.Floor(raw));
            const float saturation = 0.78f;
            const float value = 0.95f;

            HsvToRgb(hue, saturation, value, out float r, out float g, out float b);
            return new NetColor(r, g, b, 1.0f);
        }

        private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
        {
            float scaled = h * 6.0f;
            int sector = (int)Math.Floor(scaled) % 6;
            float f = scaled - (float)Math.Floor(scaled);
            float p = v * (1.0f - s);
            float q = v * (1.0f - f * s);
            float t = v * (1.0f - (1.0f - f) * s);

            switch (sector)
            {
                case 0:
                    r = v; g = t; b = p;
                    break;
                case 1:
                    r = q; g = v; b = p;
                    break;
                case 2:
                    r = p; g = v; b = t;
                    break;
                case 3:
                    r = p; g = q; b = v;
                    break;
                case 4:
                    r = t; g = p; b = v;
                    break;
                default:
                    r = v; g = p; b = q;
                    break;
            }
        }
    }
}
