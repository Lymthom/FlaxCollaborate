using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using FlaxCollaborate.Protocol;
using FlaxEditor;
using FlaxEditor.Scripting;
using FlaxEngine;
using FlaxEngine.Json;
using FlaxEngine.Utilities;
using Newtonsoft.Json.Linq;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Represents a missing local asset reference associated with a scene object or property.
    /// </summary>
    public readonly struct MissingAssetRecord
    {
        public readonly Guid AssetId;
        public readonly Guid OwnerId;
        public readonly string Detail;

        public MissingAssetRecord(Guid assetId, Guid ownerId, string detail)
        {
            AssetId = assetId;
            OwnerId = ownerId;
            Detail = detail ?? string.Empty;
        }
    }

    /// <summary>
    /// Scans typed asset references from remote scene packets and loaded scenes
    /// without treating actor/script/scene IDs as missing assets.
    /// </summary>
    public static class MissingAssetScanner
    {
        private static readonly Dictionary<string, Type> _typeCache = new Dictionary<string, Type>(StringComparer.Ordinal);
        private static readonly Dictionary<Type, Dictionary<string, Type>> _memberTypeCache = new Dictionary<Type, Dictionary<string, Type>>();

        /// <summary>
        /// Returns <c>true</c> if the asset GUID exists in the local project, engine content, or loaded scenes.
        /// </summary>
        public static bool IsAssetAvailableLocally(Guid id)
        {
            if (id == Guid.Empty)
                return true;

            if (Content.GetAssetInfo(id, out _))
                return true;

            if (!string.IsNullOrEmpty(Content.GetEditorAssetPath(id)))
                return true;

            Asset loaded = Content.GetAsset(id);
            if (loaded != null && loaded && !loaded.LastLoadFailed)
                return true;

            if (Editor.Instance?.ContentDatabase?.FindAsset(id) != null)
                return true;

            if (Level.FindScene(id) != null)
                return true;

            return false;
        }

        /// <summary>
        /// Records or prunes missing asset references from an incoming remote scene/script packet.
        /// </summary>
        public static void RecordFromRemotePacket(Packet packet, List<MissingAssetRecord> tracked)
        {
            if (packet == null || tracked == null)
                return;

            switch (packet)
            {
                case SceneSnapshotPacket snapshot:
                {
                    tracked.Clear();
                    if (snapshot.Scenes != null)
                    {
                        for (int i = 0; i < snapshot.Scenes.Count; i++)
                            ScanSceneJsonBytes(snapshot.Scenes[i]?.SceneBytes, tracked);
                    }
                    break;
                }

                case SceneLifecyclePacket lifecycle:
                {
                    if (lifecycle.IsOpened)
                        ScanSceneJsonBytes(lifecycle.Scene?.SceneBytes, tracked);
                    break;
                }

                case ActorSpawnedPacket spawned:
                {
                    if (spawned.PrefabId != Guid.Empty && !IsAssetAvailableLocally(spawned.PrefabId))
                        tracked.Add(new MissingAssetRecord(spawned.PrefabId, spawned.RootActorId, "Actor.PrefabID"));
                    ScanSceneJsonBytes(spawned.ActorBytes, tracked);
                    break;
                }

                case ActorPropertiesPacket props:
                {
                    if (!props.IsPartialPatch && props.ActorId != Guid.Empty)
                        tracked.RemoveAll(r => r.OwnerId == props.ActorId);

                    Actor actor = Level.FindActor(props.ActorId) ?? (Actor)Level.FindScene(props.ActorId);
                    string label = !string.IsNullOrEmpty(actor?.Name)
                        ? actor.Name
                        : (!string.IsNullOrEmpty(props.Name) ? props.Name : "Actor");
                    ScanObjectJson(props.ActorJson, actor?.GetType(), label, props.ActorId, tracked);
                    break;
                }

                case ScriptAddedPacket scriptAdded:
                {
                    if (scriptAdded.PrefabId != Guid.Empty && !IsAssetAvailableLocally(scriptAdded.PrefabId))
                        tracked.Add(new MissingAssetRecord(scriptAdded.PrefabId, scriptAdded.ScriptId, $"{scriptAdded.ScriptTypeName ?? "Script"}.PrefabID"));

                    Type scriptType = ResolveClrType(scriptAdded.ScriptTypeName);
                    string label = !string.IsNullOrEmpty(scriptAdded.ScriptTypeName) ? scriptAdded.ScriptTypeName : "Script";
                    ScanObjectJson(scriptAdded.ScriptJson, scriptType, label, scriptAdded.ScriptId, tracked);
                    break;
                }

                case ScriptPropertiesPacket scriptProps:
                {
                    Guid sid = scriptProps.ScriptId;
                    if (!scriptProps.IsPartialPatch && sid != Guid.Empty)
                        tracked.RemoveAll(r => r.OwnerId == sid);

                    Script script = sid != Guid.Empty ? FlaxEngine.Object.TryFind<Script>(ref sid) : null;
                    string label = script != null ? script.GetType().Name : "Script";
                    ScanObjectJson(scriptProps.ScriptJson, script?.GetType(), label, sid, tracked);
                    break;
                }

                case ActorPrefabLinkPacket prefabLink:
                {
                    if (prefabLink.IsLinked && prefabLink.PrefabIds != null)
                    {
                        for (int i = 0; i < prefabLink.PrefabIds.Length; i++)
                        {
                            Guid prefabId = prefabLink.PrefabIds[i];
                            if (prefabId != Guid.Empty && !IsAssetAvailableLocally(prefabId))
                            {
                                Guid ownerId = (prefabLink.ActorIds != null && i < prefabLink.ActorIds.Length)
                                    ? prefabLink.ActorIds[i]
                                    : Guid.Empty;
                                tracked.Add(new MissingAssetRecord(prefabId, ownerId, "Actor.PrefabID"));
                            }
                        }
                    }
                    break;
                }

                case ActorDeletedPacket deleted:
                {
                    if (deleted.ActorIds != null && deleted.ActorIds.Length > 0)
                    {
                        var removed = new HashSet<Guid>(deleted.ActorIds);
                        tracked.RemoveAll(r => removed.Contains(r.OwnerId));
                    }
                    break;
                }

                case TerrainPatchPacket terrainPatch:
                {
                    if (terrainPatch.Action == TerrainPatchAction.SetChunkMaterial
                        && terrainPatch.MaterialId != Guid.Empty
                        && !IsAssetAvailableLocally(terrainPatch.MaterialId))
                    {
                        tracked.Add(new MissingAssetRecord(terrainPatch.MaterialId, terrainPatch.TerrainId, "Terrain.ChunkOverrideMaterial"));
                    }
                    break;
                }

                case ScriptRemovedPacket scriptRemoved:
                {
                    if (scriptRemoved.ScriptId != Guid.Empty)
                        tracked.RemoveAll(r => r.OwnerId == scriptRemoved.ScriptId);
                    break;
                }
            }
        }

        /// <summary>
        /// Prunes stale tracked records, scans currently loaded scenes, and returns sorted missing asset IDs and human-readable details.
        /// </summary>
        public static void CollectMissingAssets(
            List<MissingAssetRecord> tracked,
            out List<Guid> missingIds,
            out List<string> missingDetails)
        {
            if (tracked != null)
            {
                bool hasScenes = Level.ScenesCount > 0;
                tracked.RemoveAll(r =>
                {
                    if (IsAssetAvailableLocally(r.AssetId))
                        return true;
                    if (hasScenes && r.OwnerId != Guid.Empty)
                    {
                        Guid oid = r.OwnerId;
                        if (FlaxEngine.Object.TryFind<SceneObject>(ref oid) == null)
                            return true;
                    }
                    return false;
                });
            }

            var liveRecords = new List<MissingAssetRecord>();
            int scenesCount = Level.ScenesCount;
            for (int i = 0; i < scenesCount; i++)
            {
                Scene scene = Level.GetScene(i);
                if (scene == null || !scene)
                    continue;

                try
                {
                    byte[] bytes = Level.SaveSceneToBytes(scene, false);
                    ScanSceneJsonBytes(bytes, liveRecords);
                }
                catch
                {
                    // Ignore transient scene serialization errors during unload/reload.
                }
            }

            var merged = new Dictionary<Guid, string>();
            if (tracked != null)
            {
                for (int i = 0; i < tracked.Count; i++)
                {
                    MissingAssetRecord r = tracked[i];
                    if (r.AssetId != Guid.Empty && !merged.ContainsKey(r.AssetId))
                        merged[r.AssetId] = r.Detail;
                }
            }

            for (int i = 0; i < liveRecords.Count; i++)
            {
                MissingAssetRecord r = liveRecords[i];
                if (r.AssetId != Guid.Empty && !merged.ContainsKey(r.AssetId))
                    merged[r.AssetId] = r.Detail;
            }

            missingIds = new List<Guid>(merged.Keys);
            missingIds.Sort();

            missingDetails = new List<string>(missingIds.Count);
            for (int i = 0; i < missingIds.Count; i++)
            {
                Guid id = missingIds[i];
                string label = merged[id];
                string idStr = JsonSerializer.GetStringID(id);
                missingDetails.Add(string.IsNullOrEmpty(label) ? idStr : $"{label} ({idStr})");
            }
        }

        private static void ScanSceneJsonBytes(byte[] bytes, List<MissingAssetRecord> tracked)
        {
            if (!LooksLikeJson(bytes))
                return;

            try
            {
                string json = Encoding.UTF8.GetString(bytes);
                JToken root = JToken.Parse(json);
                if (root is JObject rootObj)
                {
                    if (rootObj["Data"] is JArray dataArr)
                    {
                        for (int i = 0; i < dataArr.Count; i++)
                        {
                            if (dataArr[i] is JObject item)
                                ScanSerializedEntry(item, tracked);
                        }
                    }
                    else
                    {
                        ScanSerializedEntry(rootObj, tracked);
                    }
                }
                else if (root is JArray rootArr)
                {
                    for (int i = 0; i < rootArr.Count; i++)
                    {
                        if (rootArr[i] is JObject item)
                            ScanSerializedEntry(item, tracked);
                    }
                }
            }
            catch
            {
                // Ignore binary/non-JSON payloads.
            }
        }

        private static void ScanObjectJson(string json, Type clrType, string ownerLabel, Guid ownerId, List<MissingAssetRecord> tracked)
        {
            if (string.IsNullOrWhiteSpace(json))
                return;

            try
            {
                JToken token = JToken.Parse(json);
                if (token is JObject obj)
                    ScanJsonObject(obj, clrType, ownerLabel, ownerId, tracked, 0);
            }
            catch
            {
                // Ignore malformed JSON.
            }
        }

        private static void ScanSerializedEntry(JObject item, List<MissingAssetRecord> tracked)
        {
            Guid ownerId = ParseGuidToken(item["ID"]);
            string typeName = item["TypeName"]?.Value<string>();
            string name = item["Name"]?.Value<string>();
            string ownerLabel = !string.IsNullOrEmpty(name) ? name : (!string.IsNullOrEmpty(typeName) ? typeName : "Object");
            Type clrType = ResolveClrType(typeName);
            ScanJsonObject(item, clrType, ownerLabel, ownerId, tracked, 0);
        }

        private static void ScanJsonObject(JObject obj, Type clrType, string ownerLabel, Guid ownerId, List<MissingAssetRecord> tracked, int depth)
        {
            if (obj == null || depth > 8)
                return;

            Dictionary<string, Type> memberMap = clrType != null ? GetSerializableMembers(clrType) : null;

            foreach (JProperty prop in obj.Properties())
            {
                if (clrType == typeof(SceneReference) && string.Equals(prop.Name, "ID", StringComparison.Ordinal))
                {
                    CheckGuidToken(prop.Value, ownerLabel, ownerId, tracked);
                    continue;
                }

                if (prop.Name == "ID" ||
                    prop.Name == "ParentID" ||
                    prop.Name == "PrefabObjectID" ||
                    prop.Name == "TypeName" ||
                    prop.Name == "Name")
                {
                    continue;
                }

                if (prop.Name == "PrefabID")
                {
                    CheckGuidToken(prop.Value, $"{ownerLabel}.PrefabID", ownerId, tracked);
                    continue;
                }

                if (prop.Name == "Buffer" && prop.Value is JObject bufObj && bufObj["Entries"] is JArray entriesArr)
                {
                    for (int i = 0; i < entriesArr.Count; i++)
                    {
                        if (entriesArr[i] is JObject entryObj)
                            CheckGuidToken(entryObj["Material"], $"{ownerLabel}.Material", ownerId, tracked);
                    }
                    continue;
                }

                if (memberMap == null || !memberMap.TryGetValue(prop.Name, out Type memberType))
                    continue;

                if (IsAssetReferenceType(memberType))
                {
                    if (prop.Value.Type == JTokenType.String)
                    {
                        CheckGuidToken(prop.Value, $"{ownerLabel}.{prop.Name}", ownerId, tracked);
                    }
                    else if (prop.Value is JObject nestedAssetObj)
                    {
                        ScanJsonObject(nestedAssetObj, memberType, $"{ownerLabel}.{prop.Name}", ownerId, tracked, depth + 1);
                    }
                }
                else if (prop.Value is JArray arr && TryGetElementType(memberType, out Type elemType))
                {
                    for (int i = 0; i < arr.Count; i++)
                    {
                        JToken elem = arr[i];
                        if (IsAssetReferenceType(elemType) && elem.Type == JTokenType.String)
                            CheckGuidToken(elem, $"{ownerLabel}.{prop.Name}", ownerId, tracked);
                        else if (elem is JObject elemObj && ShouldRecurseType(elemType))
                            ScanJsonObject(elemObj, elemType, $"{ownerLabel}.{prop.Name}", ownerId, tracked, depth + 1);
                    }
                }
                else if (prop.Value is JObject nestedObj && ShouldRecurseType(memberType))
                {
                    ScanJsonObject(nestedObj, memberType, $"{ownerLabel}.{prop.Name}", ownerId, tracked, depth + 1);
                }
            }
        }

        private static void CheckGuidToken(JToken token, string detail, Guid ownerId, List<MissingAssetRecord> tracked)
        {
            Guid id = ParseGuidToken(token);
            if (id != Guid.Empty && !IsAssetAvailableLocally(id))
                tracked.Add(new MissingAssetRecord(id, ownerId, detail));
        }

        private static Guid ParseGuidToken(JToken token)
        {
            if (token == null || token.Type != JTokenType.String)
                return Guid.Empty;

            string str = token.Value<string>();
            if (string.IsNullOrWhiteSpace(str))
                return Guid.Empty;

            return JsonSerializer.ParseID(str, out Guid id) ? id : Guid.Empty;
        }

        private static bool LooksLikeJson(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0)
                return false;

            int limit = Math.Min(bytes.Length, 64);
            for (int i = 0; i < limit; i++)
            {
                byte b = bytes[i];
                if (b == (byte)' ' || b == (byte)'\t' || b == (byte)'\r' || b == (byte)'\n')
                    continue;
                return b == (byte)'{' || b == (byte)'[';
            }
            return false;
        }

        private static Type ResolveClrType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            lock (_typeCache)
            {
                if (_typeCache.TryGetValue(typeName, out Type cached))
                    return cached;
            }

            Type resolved = null;
            try
            {
                ScriptType st = TypeUtils.GetType(typeName);
                if (st != ScriptType.Null)
                    resolved = TypeUtils.GetType(st);

                if (resolved == null)
                    resolved = TypeUtils.GetManagedType(typeName);
            }
            catch
            {
                resolved = null;
            }

            lock (_typeCache)
            {
                _typeCache[typeName] = resolved;
            }
            return resolved;
        }

        private static Dictionary<string, Type> GetSerializableMembers(Type type)
        {
            lock (_memberTypeCache)
            {
                if (_memberTypeCache.TryGetValue(type, out Dictionary<string, Type> cached))
                    return cached;
            }

            var map = new Dictionary<string, Type>(StringComparer.Ordinal);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            FieldInfo[] fields = type.GetFields(flags);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo f = fields[i];
                if (f.IsPublic || f.IsDefined(typeof(SerializeAttribute), inherit: true))
                {
                    if (!map.ContainsKey(f.Name))
                        map[f.Name] = f.FieldType;
                }
            }

            PropertyInfo[] props = type.GetProperties(flags);
            for (int i = 0; i < props.Length; i++)
            {
                PropertyInfo p = props[i];
                if (p.GetIndexParameters().Length > 0)
                    continue;

                bool isPublic = (p.GetMethod != null && p.GetMethod.IsPublic) || (p.SetMethod != null && p.SetMethod.IsPublic);
                if (isPublic || p.IsDefined(typeof(SerializeAttribute), inherit: true))
                {
                    if (!map.ContainsKey(p.Name))
                        map[p.Name] = p.PropertyType;
                }
            }

            lock (_memberTypeCache)
            {
                _memberTypeCache[type] = map;
            }
            return map;
        }

        private static bool IsAssetReferenceType(Type t)
        {
            if (t == null)
                return false;

            if (typeof(Asset).IsAssignableFrom(t))
                return true;

            if (t == typeof(SceneReference) || t == typeof(FontReference))
                return true;

            return t.IsGenericType && t.GetGenericTypeDefinition() == typeof(JsonAssetReference<>);
        }

        private static bool ShouldRecurseType(Type t)
        {
            if (t == null || t.IsPrimitive || t.IsEnum)
                return false;

            if (t == typeof(string) || t == typeof(Guid) || t == typeof(decimal) || t == typeof(DateTime))
                return false;

            if (typeof(SceneObject).IsAssignableFrom(t) || t == typeof(SoftObjectReference))
                return false;

            if (t.IsValueType && string.Equals(t.Namespace, "System", StringComparison.Ordinal))
                return false;

            return true;
        }

        private static bool TryGetElementType(Type collectionType, out Type elemType)
        {
            elemType = null;
            if (collectionType == null)
                return false;

            if (collectionType.IsArray)
            {
                elemType = collectionType.GetElementType();
                return elemType != null;
            }

            if (collectionType.IsGenericType && collectionType.GetGenericTypeDefinition() == typeof(List<>))
            {
                elemType = collectionType.GetGenericArguments()[0];
                return elemType != null;
            }

            Type[] interfaces = collectionType.GetInterfaces();
            for (int i = 0; i < interfaces.Length; i++)
            {
                Type iface = interfaces[i];
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IList<>))
                {
                    elemType = iface.GetGenericArguments()[0];
                    return elemType != null;
                }
            }

            return false;
        }
    }
}
