using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FlaxEngine;
using FlaxEngine.Json;
using Newtonsoft.Json.Linq;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Computes a deterministic SHA-256 checksum across all currently loaded scenes and their actor/script hierarchies.
    /// </summary>
    public static class SceneChecksumCalculator
    {
        /// <summary>
        /// Computes a canonical SHA-256 checksum of all loaded scenes, returning the hex digest,
        /// loaded scene count, and total serialized actor count.
        /// </summary>
        public static (string Sha256, int SceneCount, int ActorCount) ComputeLoadedScenesChecksum()
        {
            int rawSceneCount = Level.ScenesCount;
            var scenes = new List<Scene>(rawSceneCount);
            for (int i = 0; i < rawSceneCount; i++)
            {
                Scene scene = Level.GetScene(i);
                if (scene != null && scene)
                    scenes.Add(scene);
            }

            scenes.Sort((a, b) => a.ID.CompareTo(b.ID));

            var actors = new List<Actor>();
            for (int i = 0; i < scenes.Count; i++)
                CollectActors(scenes[i], actors);

            actors.Sort((a, b) => a.ID.CompareTo(b.ID));

            var sb = new StringBuilder(actors.Count * 256 + scenes.Count * 128);
            for (int i = 0; i < scenes.Count; i++)
            {
                sb.Append("S|")
                  .Append(scenes[i].ID.ToString("N")).Append('|')
                  .Append(scenes[i].Name ?? string.Empty)
                  .Append('\n');
            }

            var scriptScratch = new List<Script>();
            var tagScratch = new List<string>();
            for (int i = 0; i < actors.Count; i++)
            {
                Actor actor = actors[i];
                Guid parentId = actor.Parent != null ? actor.Parent.ID : Guid.Empty;
                Transform t = actor.LocalTransform;

                sb.Append("A|")
                  .Append(actor.ID.ToString("N")).Append('|')
                  .Append(parentId.ToString("N")).Append('|')
                  .Append(actor.OrderInParent.ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(actor.Name ?? string.Empty).Append('|')
                  .Append(actor.IsActive ? '1' : '0').Append('|');

                AppendVec3(sb, t.Translation);
                sb.Append('|');
                AppendCanonicalQuaternion(sb, t.Orientation);
                sb.Append('|');
                AppendFloat3(sb, t.Scale);
                sb.Append('|');

                sb.Append(((uint)actor.StaticFlags).ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(actor.Layer.ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(((uint)actor.HideFlags).ToString(CultureInfo.InvariantCulture)).Append('|')
                  .Append(actor.PrefabID.ToString("N")).Append('|')
                  .Append(actor.PrefabObjectID.ToString("N")).Append('|');

                tagScratch.Clear();
                var tags = actor.Tags;
                if (tags != null)
                {
                    for (int j = 0; j < tags.Length; j++)
                        tagScratch.Add(tags[j].ToString());
                    tagScratch.Sort(StringComparer.Ordinal);
                }
                sb.Append(string.Join(",", tagScratch)).Append('|')
                  .Append(CanonicalizeJson(actor.ToJson(), ActorSkippedJsonKeys)).Append('\n');

                Script[] scripts = actor.Scripts;
                if (scripts != null && scripts.Length > 0)
                {
                    scriptScratch.Clear();
                    for (int j = 0; j < scripts.Length; j++)
                    {
                        Script script = scripts[j];
                        if (script != null && script)
                            scriptScratch.Add(script);
                    }

                    scriptScratch.Sort((a, b) => a.ID.CompareTo(b.ID));

                    for (int j = 0; j < scriptScratch.Count; j++)
                    {
                        Script script = scriptScratch[j];
                        sb.Append("C|")
                          .Append(script.ID.ToString("N")).Append('|')
                          .Append(script.TypeName ?? string.Empty).Append('|')
                          .Append(script.Enabled ? '1' : '0').Append('|')
                          .Append(script.OrderInParent.ToString(CultureInfo.InvariantCulture)).Append('|')
                          .Append(CanonicalizeJson(JsonSerializer.Serialize(script), ScriptSkippedJsonKeys)).Append('\n');
                    }
                }
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
            byte[] hash = SHA256.HashData(utf8);
            return (Convert.ToHexString(hash).ToLowerInvariant(), scenes.Count, actors.Count);
        }

        private static void CollectActors(Actor parent, List<Actor> actors)
        {
            Actor[] children = parent.Children;
            if (children == null)
                return;

            for (int i = 0; i < children.Length; i++)
            {
                Actor child = children[i];
                if (child == null || !child)
                    continue;
                if ((child.HideFlags & HideFlags.DontSave) != 0)
                    continue;

                actors.Add(child);
                CollectActors(child, actors);
            }
        }

        private static void AppendVec3(StringBuilder sb, Vector3 v)
        {
            sb.Append(FormatQuantized(v.X)).Append(',')
              .Append(FormatQuantized(v.Y)).Append(',')
              .Append(FormatQuantized(v.Z));
        }

        private static void AppendFloat3(StringBuilder sb, Float3 v)
        {
            sb.Append(FormatQuantized(v.X)).Append(',')
              .Append(FormatQuantized(v.Y)).Append(',')
              .Append(FormatQuantized(v.Z));
        }

        private static void AppendCanonicalQuaternion(StringBuilder sb, Quaternion q)
        {
            float qx = q.X;
            float qy = q.Y;
            float qz = q.Z;
            float qw = q.W;

            // Canonicalize sign so q and -q produce identical hashes.
            if (qw < 0f || (qw == 0f && (qz < 0f || (qz == 0f && (qy < 0f || (qy == 0f && qx < 0f))))))
            {
                qx = -qx;
                qy = -qy;
                qz = -qz;
                qw = -qw;
            }

            sb.Append(FormatQuantized(qx)).Append(',')
              .Append(FormatQuantized(qy)).Append(',')
              .Append(FormatQuantized(qz)).Append(',')
              .Append(FormatQuantized(qw));
        }

        private static string FormatQuantized(double value)
        {
            double rounded = Math.Round(value, 3);
            if (rounded == 0.0)
                rounded = 0.0;
            return rounded.ToString("F3", CultureInfo.InvariantCulture);
        }

        private const int MaxCanonicalJsonLength = 1_048_576;

        private static readonly HashSet<string> ActorSkippedJsonKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "ID", "ParentID", "OrderInParent", "Name", "IsActive",
            "Transform", "LocalTransform", "StaticFlags", "Layer",
            "PrefabID", "PrefabObjectID", "HideFlags", "Tags"
        };

        private static readonly HashSet<string> ScriptSkippedJsonKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "ID", "ParentID", "OrderInParent", "Name", "Enabled",
            "PrefabID", "PrefabObjectID", "TypeName"
        };

        private static string CanonicalizeJson(string json, HashSet<string> skippedRootKeys)
        {
            if (string.IsNullOrEmpty(json) || json.Length > MaxCanonicalJsonLength)
                return string.Empty;

            try
            {
                JToken token = JToken.Parse(json);
                JToken normalized = NormalizeToken(token, skippedRootKeys);
                return normalized.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static JToken NormalizeToken(JToken token, HashSet<string> skippedKeys)
        {
            switch (token.Type)
            {
                case JTokenType.Object:
                {
                    var obj = (JObject)token;
                    var sorted = new JObject();
                    var props = new List<JProperty>(obj.Properties());
                    props.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                    for (int i = 0; i < props.Count; i++)
                    {
                        if (skippedKeys != null && skippedKeys.Contains(props[i].Name))
                            continue;
                        sorted.Add(props[i].Name, NormalizeToken(props[i].Value, null));
                    }
                    return sorted;
                }
                case JTokenType.Array:
                {
                    var arr = (JArray)token;
                    var result = new JArray();
                    for (int i = 0; i < arr.Count; i++)
                        result.Add(NormalizeToken(arr[i], null));
                    return result;
                }
                case JTokenType.Float:
                {
                    return new JValue(FormatQuantized(token.Value<double>()));
                }
                default:
                    return token.DeepClone();
            }
        }
    }
}
