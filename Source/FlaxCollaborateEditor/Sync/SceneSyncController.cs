using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;
using FlaxEditor;
using FlaxEditor.Gizmo;
using FlaxEditor.SceneGraph;
using FlaxEngine;
using FlaxEngine.Json;
using FlaxEngine.Utilities;
using Newtonsoft.Json.Linq;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Coordinates real-time scene synchronization, gizmo edit-lock enforcement,
    /// soft selection sync, Play Mode packet queuing, and Undo/Redo diff broadcasting.
    /// </summary>
    public sealed class SceneSyncController
    {
        private const long LiveTransformIntervalMs = 33; // ~30 Hz

        private ICollaborateSession _session;
        private bool _attached;
        private bool _isApplyingRemote;
        private bool _wasInPlayMode;

        private readonly HashSet<Actor> _pendingCreatedActors = new HashSet<Actor>();
        private readonly HashSet<Guid> _pendingDeletedActors = new HashSet<Guid>();
        private readonly Queue<Packet> _playModeBacklog = new Queue<Packet>();

        private readonly Dictionary<Actor, Transform> _lockedDragRevertTransforms = new Dictionary<Actor, Transform>();
        private readonly List<Guid> _acquiredDragLocks = new List<Guid>();
        private readonly List<MissingAssetRecord> _trackedMissingAssets = new List<MissingAssetRecord>();
        private long _lastTransformBroadcastMs;

        private TransformGizmo _hookedGizmo;

        /// <summary>
        /// Gets the missing local asset references recorded from incoming remote packets.
        /// </summary>
        public List<MissingAssetRecord> TrackedMissingAssets => _trackedMissingAssets;

        /// <summary>
        /// Gets a value indicating whether remote scene changes are currently being applied.
        /// </summary>
        public bool IsApplyingRemote => _isApplyingRemote;

        /// <summary>
        /// Gets a value indicating whether the local editor is idle and safe for deterministic scene checksum comparison.
        /// </summary>
        public bool IsLocalIdleForChecksum =>
            !_isApplyingRemote &&
            (_session == null || !_session.IsCatchingUp) &&
            !IsInPlayMode() &&
            _pendingCreatedActors.Count == 0 &&
            _pendingDeletedActors.Count == 0 &&
            _acquiredDragLocks.Count == 0;

        /// <summary>
        /// Raised after a remote scene mutation packet (snapshot, spawn, delete, properties, or lifecycle) has been applied.
        /// </summary>
        public event Action SceneMutatedRemotely;

        /// <summary>
        /// Attaches this controller to an active collaboration session and hooks editor/level events.
        /// </summary>
        public void Attach(ICollaborateSession session)
        {
            if (session == null)
                throw new ArgumentNullException(nameof(session));

            if (_attached)
                Detach();

            _session = session;
            _attached = true;
            _wasInPlayMode = IsInPlayMode();

            Level.ActorSpawned += OnActorSpawned;
            Level.ActorDeleted += OnActorDeleted;
            Level.ActorParentChanged += OnActorParentChanged;
            Level.ActorOrderInParentChanged += OnActorOrderInParentChanged;
            Level.ActorNameChanged += OnActorNameChanged;
            Level.ActorActiveChanged += OnActorActiveChanged;
            Level.SceneLoaded += OnSceneLoaded;
            Level.SceneUnloading += OnSceneUnloading;

            Scripting.LateUpdate += OnLateUpdate;

            Editor.Instance.Undo.ActionDone += OnUndoActionChanged;
            Editor.Instance.Undo.UndoDone += OnUndoActionChanged;
            Editor.Instance.Undo.RedoDone += OnUndoActionChanged;

            Editor.Instance.SceneEditing.SelectionChanged += OnSelectionChanged;
            Editor.Instance.StateMachine.StateChanged += OnEditorStateChanged;

            HookTransformGizmo();
        }

        /// <summary>
        /// Detaches from the current session and unhooks all editor/level events.
        /// </summary>
        public void Detach()
        {
            if (!_attached)
                return;

            _attached = false;

            Level.ActorSpawned -= OnActorSpawned;
            Level.ActorDeleted -= OnActorDeleted;
            Level.ActorParentChanged -= OnActorParentChanged;
            Level.ActorOrderInParentChanged -= OnActorOrderInParentChanged;
            Level.ActorNameChanged -= OnActorNameChanged;
            Level.ActorActiveChanged -= OnActorActiveChanged;
            Level.SceneLoaded -= OnSceneLoaded;
            Level.SceneUnloading -= OnSceneUnloading;

            Scripting.LateUpdate -= OnLateUpdate;

            if (Editor.Instance != null)
            {
                Editor.Instance.Undo.ActionDone -= OnUndoActionChanged;
                Editor.Instance.Undo.UndoDone -= OnUndoActionChanged;
                Editor.Instance.Undo.RedoDone -= OnUndoActionChanged;

                Editor.Instance.SceneEditing.SelectionChanged -= OnSelectionChanged;
                Editor.Instance.StateMachine.StateChanged -= OnEditorStateChanged;
            }

            UnhookTransformGizmo();

            _pendingCreatedActors.Clear();
            _pendingDeletedActors.Clear();
            _playModeBacklog.Clear();
            _lockedDragRevertTransforms.Clear();
            _acquiredDragLocks.Clear();
            _trackedMissingAssets.Clear();
            _session = null;
        }

        private void HookTransformGizmo()
        {
            var gizmo = Editor.Instance?.Windows?.EditWin?.Viewport?.TransformGizmo;
            if (gizmo == null)
                return;

            _hookedGizmo = gizmo;
            _hookedGizmo.TransformingStarted += OnTransformingStarted;
            _hookedGizmo.TransformingEnded += OnTransformingEnded;
            _hookedGizmo.ApplyTransformation += OnApplyTransformation;
        }

        private void UnhookTransformGizmo()
        {
            if (_hookedGizmo == null)
                return;

            _hookedGizmo.TransformingStarted -= OnTransformingStarted;
            _hookedGizmo.TransformingEnded -= OnTransformingEnded;
            _hookedGizmo.ApplyTransformation -= OnApplyTransformation;
            _hookedGizmo = null;
        }

        private bool ShouldIgnoreLocalEvents()
        {
            return _isApplyingRemote || _session == null || !_session.IsRunning || _session.IsCatchingUp || IsInPlayMode();
        }

        private static bool IsInPlayMode()
        {
            var sm = Editor.Instance?.StateMachine;
            if (sm == null)
                return false;

            return sm.IsPlayMode || sm.CurrentState == sm.PlayingState;
        }

        #region Local Level & Editor Event Handlers

        private void OnActorSpawned(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene)
                return;

            _pendingDeletedActors.Remove(actor.ID);
            _pendingCreatedActors.Add(actor);
        }

        private void OnActorDeleted(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene)
                return;

            if (!_pendingCreatedActors.Remove(actor))
                _pendingDeletedActors.Add(actor.ID);
        }

        private void OnLateUpdate()
        {
            if (ShouldIgnoreLocalEvents())
                return;

            if (_pendingCreatedActors.Count > 0)
            {
                var roots = FilterTopLevelActors(_pendingCreatedActors);
                _pendingCreatedActors.Clear();

                for (int i = 0; i < roots.Count; i++)
                {
                    Actor root = roots[i];
                    if (root == null || !root)
                        continue;

                    byte[] bytes = Actor.ToBytes(new[] { root });
                    if (bytes == null || bytes.Length == 0)
                        continue;

                    _session.SendPacket(new ActorSpawnedPacket
                    {
                        RootActorId = root.ID,
                        ParentId = root.Parent != null ? root.Parent.ID : Guid.Empty,
                        OrderInParent = root.OrderInParent,
                        PrefabId = root.PrefabID,
                        PrefabObjectId = root.PrefabObjectID,
                        ActorBytes = bytes
                    });
                }
            }

            if (_pendingDeletedActors.Count > 0)
            {
                Guid[] deleted = _pendingDeletedActors.ToArray();
                _pendingDeletedActors.Clear();

                _session.SendPacket(new ActorDeletedPacket
                {
                    ActorIds = deleted
                });
            }
        }

        private static List<Actor> FilterTopLevelActors(HashSet<Actor> actors)
        {
            var result = new List<Actor>();
            foreach (Actor actor in actors)
            {
                if (actor == null || !actor || actor is Scene)
                    continue;

                bool hasPendingAncestor = false;
                Actor parent = actor.Parent;
                while (parent != null && !(parent is Scene))
                {
                    if (actors.Contains(parent))
                    {
                        hasPendingAncestor = true;
                        break;
                    }
                    parent = parent.Parent;
                }

                if (!hasPendingAncestor)
                    result.Add(actor);
            }
            return result;
        }

        private void OnActorParentChanged(Actor actor, Actor prevParent)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene || _pendingCreatedActors.Contains(actor))
                return;

            Guid newParentId = actor.Parent != null ? actor.Parent.ID : Guid.Empty;
            _session.SendPacket(new ActorParentChangedPacket
            {
                ActorId = actor.ID,
                NewParentId = newParentId,
                NewOrderInParent = actor.OrderInParent,
                LocalTransform = FlaxSerializationBridge.ToNet(actor.LocalTransform)
            });
        }

        private void OnActorOrderInParentChanged(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene || _pendingCreatedActors.Contains(actor))
                return;

            _session.SendPacket(new ActorOrderChangedPacket
            {
                ActorId = actor.ID,
                OrderInParent = actor.OrderInParent
            });
        }

        private void OnActorNameChanged(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene || _pendingCreatedActors.Contains(actor))
                return;

            _session.SendPacket(new ActorNameChangedPacket
            {
                ActorId = actor.ID,
                Name = actor.Name ?? string.Empty
            });
        }

        private void OnActorActiveChanged(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene || _pendingCreatedActors.Contains(actor))
                return;

            _session.SendPacket(new ActorActiveChangedPacket
            {
                ActorId = actor.ID,
                IsActive = actor.IsActive
            });
        }

        private void OnSceneLoaded(Scene scene, Guid sceneId)
        {
            if (ShouldIgnoreLocalEvents() || scene == null || !scene)
                return;

            byte[] bytes = Level.SaveSceneToBytes(scene, false);
            if (bytes == null || bytes.Length == 0)
                return;

            _session.SendPacket(new SceneLifecyclePacket
            {
                IsOpened = true,
                SceneId = scene.ID,
                Scene = new SceneEntryDto
                {
                    SceneId = scene.ID,
                    Name = scene.Name ?? string.Empty,
                    Path = scene.Path ?? string.Empty,
                    SceneBytes = bytes
                }
            });
        }

        private void OnSceneUnloading(Scene scene, Guid sceneId)
        {
            if (ShouldIgnoreLocalEvents())
                return;

            Guid id = scene != null ? scene.ID : sceneId;
            if (id == Guid.Empty)
                return;

            _session.SendPacket(new SceneLifecyclePacket
            {
                IsOpened = false,
                SceneId = id,
                Scene = null
            });
        }

        private void OnSelectionChanged()
        {
            if (_session == null || !_session.IsRunning || IsInPlayMode())
                return;

            var selection = Editor.Instance.SceneEditing.Selection;
            var ids = new List<Guid>(selection.Count);
            for (int i = 0; i < selection.Count; i++)
            {
                if (selection[i] is ActorNode actorNode && actorNode.Actor != null && !(actorNode.Actor is Scene))
                    ids.Add(actorNode.Actor.ID);
            }

            _session.SendPacket(new SelectionChangedPacket
            {
                UserId = _session.LocalUser.Id,
                SelectedActorIds = ids.ToArray()
            });
        }

        private void OnEditorStateChanged()
        {
            if (_session == null || !_session.IsRunning)
                return;

            var sm = Editor.Instance.StateMachine;
            bool isPlaying = IsInPlayMode();

            if (!_wasInPlayMode && isPlaying)
            {
                _wasInPlayMode = true;
                _session.SendPacket(new UserStatusChangedPacket
                {
                    UserId = _session.LocalUser.Id,
                    Status = UserActivityStatus.Playing
                });
            }
            else if (_wasInPlayMode && sm.CurrentState == sm.EditingSceneState)
            {
                _wasInPlayMode = false;
                _session.SendPacket(new UserStatusChangedPacket
                {
                    UserId = _session.LocalUser.Id,
                    Status = UserActivityStatus.Editing
                });

                DrainPlayModeBacklog();
            }
        }

        private void DrainPlayModeBacklog()
        {
            while (_playModeBacklog.Count > 0)
            {
                Packet queued = _playModeBacklog.Dequeue();
                ApplyRemotePacket(queued);
            }
        }

        #endregion

        #region Gizmo Lock & Live Transform Sync

        private void OnTransformingStarted()
        {
            if (ShouldIgnoreLocalEvents() || _hookedGizmo == null)
                return;

            _lockedDragRevertTransforms.Clear();
            _acquiredDragLocks.Clear();
            _lastTransformBroadcastMs = 0;

            var unlockedIds = new List<Guid>();
            var selectedParents = _hookedGizmo.SelectedParents;
            for (int i = 0; i < selectedParents.Count; i++)
            {
                Actor actor = Level.FindActor(selectedParents[i].ID);
                if (actor == null || actor is Scene)
                    continue;

                if (_session.TryGetLockOwner(actor.ID, out int ownerId) && ownerId != _session.LocalUser.Id)
                {
                    _lockedDragRevertTransforms[actor] = actor.LocalTransform;
                    string ownerName = _session.GetUser(ownerId)?.Name ?? "another user";
                    Editor.Instance.UI.AddStatusMessage($"'{actor.Name}' is locked by {ownerName}");
                }
                else
                {
                    unlockedIds.Add(actor.ID);
                }
            }

            if (unlockedIds.Count == 0)
                return;

            Guid[] idsArray = unlockedIds.ToArray();
            if (_session is CollaborateServer server)
            {
                if (server.TryAcquireLocalLocks(idsArray, out string conflictUser))
                {
                    _acquiredDragLocks.AddRange(idsArray);
                }
                else
                {
                    for (int i = 0; i < idsArray.Length; i++)
                    {
                        Actor actor = Level.FindActor(idsArray[i]);
                        if (actor != null)
                            _lockedDragRevertTransforms[actor] = actor.LocalTransform;
                    }
                    Editor.Instance.UI.AddStatusMessage($"Transform locked by {conflictUser ?? "another user"}");
                }
            }
            else if (_session is CollaborateClient client)
            {
                client.RequestEditLock(idsArray, true);
                _acquiredDragLocks.AddRange(idsArray);
            }
        }

        private void OnApplyTransformation(
            List<SceneGraphNode> selection,
            ref Vector3 translationDelta,
            ref Quaternion rotationDelta,
            ref Vector3 scaleDelta)
        {
            if (ShouldIgnoreLocalEvents())
                return;

            RevertLockedActors();

            long now = Environment.TickCount64;
            if (now - _lastTransformBroadcastMs < LiveTransformIntervalMs)
                return;

            _lastTransformBroadcastMs = now;
            BroadcastSelectedTransforms(isFinal: false);
        }

        private void OnTransformingEnded()
        {
            if (_session == null || !_session.IsRunning || IsInPlayMode())
            {
                _lockedDragRevertTransforms.Clear();
                _acquiredDragLocks.Clear();
                return;
            }

            RevertLockedActors();
            BroadcastSelectedTransforms(isFinal: true);

            if (_acquiredDragLocks.Count > 0)
            {
                Guid[] lockIds = _acquiredDragLocks.ToArray();
                if (_session is CollaborateServer server)
                    server.ReleaseLocalLocks(lockIds);
                else if (_session is CollaborateClient client)
                    client.RequestEditLock(lockIds, false);

                _acquiredDragLocks.Clear();
            }

            _lockedDragRevertTransforms.Clear();
        }

        private void RevertLockedActors()
        {
            if (_lockedDragRevertTransforms.Count == 0)
                return;

            foreach (var kvp in _lockedDragRevertTransforms)
            {
                Actor actor = kvp.Key;
                if (actor != null && actor)
                    actor.LocalTransform = kvp.Value;
            }
        }

        private void BroadcastSelectedTransforms(bool isFinal)
        {
            if (_hookedGizmo == null)
                return;

            var selectedParents = _hookedGizmo.SelectedParents;
            var ids = new List<Guid>(selectedParents.Count);
            var transforms = new List<NetTransform>(selectedParents.Count);

            for (int i = 0; i < selectedParents.Count; i++)
            {
                Actor actor = Level.FindActor(selectedParents[i].ID);
                if (actor == null || actor is Scene || _lockedDragRevertTransforms.ContainsKey(actor))
                    continue;

                ids.Add(actor.ID);
                transforms.Add(FlaxSerializationBridge.ToNet(actor.LocalTransform));
            }

            if (ids.Count > 0)
            {
                _session.SendPacket(new ActorTransformPacket
                {
                    ActorIds = ids.ToArray(),
                    LocalTransforms = transforms.ToArray(),
                    IsFinal = isFinal
                });
            }
        }

        #endregion

        #region Undo / Redo Diff Broadcasting

        private void OnUndoActionChanged(IUndoAction action)
        {
            if (ShouldIgnoreLocalEvents() || action == null)
                return;

            BroadcastUndoAction(action);
        }

        private void BroadcastUndoAction(IUndoAction action)
        {
            if (action == null)
                return;

            if (action is MultiUndoAction multi)
            {
                if (multi.Actions != null)
                {
                    for (int i = 0; i < multi.Actions.Length; i++)
                        BroadcastUndoAction(multi.Actions[i]);
                }
                return;
            }

            if (action is TransformObjectsAction transformAction)
            {
                var selection = transformAction.Data.Selection;
                if (selection == null || selection.Length == 0)
                    return;

                var ids = new List<Guid>(selection.Length);
                var transforms = new List<NetTransform>(selection.Length);
                for (int i = 0; i < selection.Length; i++)
                {
                    if (selection[i] == null)
                        continue;

                    Actor actor = Level.FindActor(selection[i].ID);
                    if (actor == null || actor is Scene)
                        continue;

                    ids.Add(actor.ID);
                    transforms.Add(FlaxSerializationBridge.ToNet(actor.LocalTransform));
                }

                if (ids.Count > 0)
                {
                    _session.SendPacket(new ActorTransformPacket
                    {
                        ActorIds = ids.ToArray(),
                        LocalTransforms = transforms.ToArray(),
                        IsFinal = true
                    });
                }
                return;
            }

            if (action is UndoActionObject objAction)
            {
                object target = objAction.Target;
                Actor actor = target as Actor ?? (target as ActorNode)?.Actor;
                if (actor != null && actor)
                {
                    string fullJson = actor.ToJson();
                    string patchJson = BuildPartialJsonPatch(objAction, fullJson, out bool isPartial);
                    _session.SendPacket(new ActorPropertiesPacket
                    {
                        ActorId = actor.ID,
                        ActorJson = patchJson,
                        Name = actor.Name ?? string.Empty,
                        IsActive = actor.IsActive,
                        LocalTransform = FlaxSerializationBridge.ToNet(actor.LocalTransform),
                        IsPartialPatch = isPartial
                    });
                }
                else if (target is Script script && script && script.Actor != null)
                {
                    string fullJson = JsonSerializer.Serialize(script);
                    string patchJson = BuildPartialJsonPatch(objAction, fullJson, out bool isPartial);
                    _session.SendPacket(new ScriptPropertiesPacket
                    {
                        ActorId = script.Actor.ID,
                        ScriptId = script.ID,
                        Enabled = script.Enabled,
                        OrderInParent = script.OrderInParent,
                        ScriptJson = patchJson,
                        IsPartialPatch = isPartial
                    });
                }
                return;
            }

            string fullName = action.GetType().FullName;
            if (fullName == "FlaxEditor.Actions.AddRemoveScript")
            {
                HandleAddRemoveScriptUndo(action);
            }
            else if (fullName == "FlaxEditor.Actions.ChangeScriptAction")
            {
                HandleChangeScriptUndo(action);
            }
            else if (fullName == "FlaxEditor.Actions.BreakPrefabLinkAction")
            {
                HandleBreakPrefabLinkUndo(action);
            }
            else if (fullName == "FlaxEditor.Actions.EditSplineAction")
            {
                HandleActorIdFieldUndo(action, "_splineId");
            }
            else if (fullName == "FlaxEditor.Tools.Foliage.Undo.EditFoliageAction")
            {
                HandleActorIdFieldUndo(action, "_foliageId");
            }
        }

        private void HandleActorIdFieldUndo(IUndoAction action, string fieldName)
        {
            if (!TryGetPrivateField(action, fieldName, out Guid actorId) || actorId == Guid.Empty)
                return;

            Actor actor = Level.FindActor(actorId);
            if (actor == null || !actor)
                return;

            _session.SendPacket(new ActorPropertiesPacket
            {
                ActorId = actor.ID,
                ActorJson = actor.ToJson(),
                Name = actor.Name ?? string.Empty,
                IsActive = actor.IsActive,
                LocalTransform = FlaxSerializationBridge.ToNet(actor.LocalTransform),
                IsPartialPatch = false
            });
        }

        private static string BuildPartialJsonPatch(UndoActionObject objAction, string fullJson, out bool isPartial)
        {
            isPartial = false;
            if (string.IsNullOrEmpty(fullJson))
                return fullJson;

            try
            {
                var prepared = objAction.PrepareData();
                var diff = prepared.Diff;
                if (diff == null)
                    return fullJson;

                var modifiedTopLevel = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in diff)
                {
                    string path = item.MemberPath.Path;
                    if (string.IsNullOrEmpty(path))
                        continue;

                    int dotIdx = path.IndexOf('.');
                    int bracketIdx = path.IndexOf('[');
                    int splitIdx = dotIdx >= 0 && bracketIdx >= 0
                        ? Math.Min(dotIdx, bracketIdx)
                        : Math.Max(dotIdx, bracketIdx);
                    string topLevel = splitIdx >= 0 ? path.Substring(0, splitIdx) : path;
                    if (!string.IsNullOrEmpty(topLevel))
                        modifiedTopLevel.Add(topLevel);
                }

                if (modifiedTopLevel.Count == 0)
                    return fullJson;

                JObject source = JObject.Parse(fullJson);
                var patch = new JObject();
                foreach (string key in modifiedTopLevel)
                {
                    if (source.TryGetValue(key, StringComparison.Ordinal, out JToken value))
                        patch[key] = value;
                }

                if (patch.Count == 0)
                    return fullJson;

                isPartial = true;
                return patch.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch
            {
                isPartial = false;
                return fullJson;
            }
        }

        private void HandleAddRemoveScriptUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_scriptId", out Guid scriptId))
                return;
            TryGetPrivateField(action, "_parentId", out Guid parentId);

            Script liveScript = FlaxEngine.Object.TryFind<Script>(ref scriptId);
            if (liveScript != null && liveScript && liveScript.Actor != null)
            {
                _session.SendPacket(new ScriptAddedPacket
                {
                    ActorId = liveScript.Actor.ID,
                    ScriptId = liveScript.ID,
                    ScriptTypeName = liveScript.TypeName,
                    Enabled = liveScript.Enabled,
                    OrderInParent = liveScript.OrderInParent,
                    PrefabId = liveScript.PrefabID,
                    PrefabObjectId = liveScript.PrefabObjectID,
                    ScriptJson = JsonSerializer.Serialize(liveScript)
                });
            }
            else
            {
                _session.SendPacket(new ScriptRemovedPacket
                {
                    ActorId = parentId,
                    ScriptId = scriptId
                });
            }
        }

        private void HandleChangeScriptUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_scriptId", out Guid scriptId))
                return;

            Script liveScript = FlaxEngine.Object.TryFind<Script>(ref scriptId);
            if (liveScript != null && liveScript && liveScript.Actor != null)
            {
                _session.SendPacket(new ScriptPropertiesPacket
                {
                    ActorId = liveScript.Actor.ID,
                    ScriptId = liveScript.ID,
                    Enabled = liveScript.Enabled,
                    OrderInParent = liveScript.OrderInParent,
                    ScriptJson = JsonSerializer.Serialize(liveScript)
                });
            }
        }

        private void HandleBreakPrefabLinkUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_actorId", out Guid actorId))
                return;

            Actor root = Level.FindActor(actorId);
            if (root == null || !root)
                return;

            var actorIds = new List<Guid>();
            var prefabIds = new List<Guid>();
            var prefabObjIds = new List<Guid>();
            CollectPrefabLinkHierarchy(root, actorIds, prefabIds, prefabObjIds);

            _session.SendPacket(new ActorPrefabLinkPacket
            {
                ActorIds = actorIds.ToArray(),
                PrefabIds = prefabIds.ToArray(),
                PrefabObjectIds = prefabObjIds.ToArray(),
                IsLinked = root.HasPrefabLink
            });
        }

        private static void CollectPrefabLinkHierarchy(
            Actor actor,
            List<Guid> actorIds,
            List<Guid> prefabIds,
            List<Guid> prefabObjIds)
        {
            actorIds.Add(actor.ID);
            prefabIds.Add(actor.PrefabID);
            prefabObjIds.Add(actor.PrefabObjectID);

            Actor[] children = actor.Children;
            if (children == null)
                return;

            for (int i = 0; i < children.Length; i++)
            {
                if (children[i] != null)
                    CollectPrefabLinkHierarchy(children[i], actorIds, prefabIds, prefabObjIds);
            }
        }

        private static bool TryGetPrivateField<T>(object instance, string fieldName, out T value)
        {
            value = default;
            if (instance == null)
                return false;

            FieldInfo field = instance.GetType().GetField(
                fieldName,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field == null)
                return false;

            object raw = field.GetValue(instance);
            if (raw is T typed)
            {
                value = typed;
                return true;
            }
            return false;
        }

        #endregion

        #region Remote Packet Application

        /// <summary>
        /// Applies an incoming scene synchronization packet (or queues it if the local editor is in Play Mode).
        /// </summary>
        public void ApplyRemotePacket(Packet packet)
        {
            if (packet == null)
                return;

            if (IsScenePacket(packet) && IsInPlayMode())
            {
                _playModeBacklog.Enqueue(packet);
                return;
            }

            if (packet is SceneSnapshotPacket snapshot)
            {
                bool applied = SceneSnapshotManager.ApplySceneSnapshot(
                    snapshot.Scenes,
                    promptIfUnsaved: !snapshot.IsResync,
                    setApplyingRemote: applying => _isApplyingRemote = applying);
                if (applied)
                {
                    MissingAssetScanner.RecordFromRemotePacket(snapshot, _trackedMissingAssets);
                    SceneMutatedRemotely?.Invoke();
                }
                return;
            }

            bool mutated = false;
            _isApplyingRemote = true;
            try
            {
                switch (packet)
                {
                    case ActorSpawnedPacket spawned:
                        ApplyActorSpawned(spawned);
                        mutated = true;
                        break;
                    case ActorDeletedPacket deleted:
                        ApplyActorDeleted(deleted);
                        mutated = true;
                        break;
                    case ActorTransformPacket transform:
                        ApplyActorTransform(transform);
                        mutated = transform.IsFinal;
                        break;
                    case ActorParentChangedPacket parentChanged:
                        ApplyActorParentChanged(parentChanged);
                        mutated = true;
                        break;
                    case ActorOrderChangedPacket orderChanged:
                        ApplyActorOrderChanged(orderChanged);
                        mutated = true;
                        break;
                    case ActorNameChangedPacket nameChanged:
                        ApplyActorNameChanged(nameChanged);
                        mutated = true;
                        break;
                    case ActorActiveChangedPacket activeChanged:
                        ApplyActorActiveChanged(activeChanged);
                        mutated = true;
                        break;
                    case ActorPropertiesPacket props:
                        ApplyActorProperties(props);
                        mutated = true;
                        break;
                    case ScriptAddedPacket scriptAdded:
                        ApplyScriptAdded(scriptAdded);
                        mutated = true;
                        break;
                    case ScriptRemovedPacket scriptRemoved:
                        ApplyScriptRemoved(scriptRemoved);
                        mutated = true;
                        break;
                    case ScriptPropertiesPacket scriptProps:
                        ApplyScriptProperties(scriptProps);
                        mutated = true;
                        break;
                    case ActorPrefabLinkPacket prefabLink:
                        ApplyActorPrefabLink(prefabLink);
                        mutated = true;
                        break;
                    case SceneLifecyclePacket lifecycle:
                        ApplySceneLifecycle(lifecycle);
                        mutated = true;
                        break;
                }
            }
            finally
            {
                _isApplyingRemote = false;
            }

            if (mutated)
            {
                MissingAssetScanner.RecordFromRemotePacket(packet, _trackedMissingAssets);
                SceneMutatedRemotely?.Invoke();
            }
        }

        private static bool IsScenePacket(Packet packet)
        {
            return (packet.Id >= PacketId.SceneSnapshot && packet.Id <= PacketId.ActorPrefabLink) ||
                   packet.Id == PacketId.SceneLifecycle;
        }

        private static Actor ResolveParentActor(Guid parentId)
        {
            return Level.FindActor(parentId) ??
                   (Actor)Level.FindScene(parentId) ??
                   (Level.ScenesCount > 0 ? (Actor)Level.GetScene(0) : null);
        }

        private static void ApplyActorSpawned(ActorSpawnedPacket pkt)
        {
            if (pkt.ActorBytes == null || pkt.ActorBytes.Length == 0)
                return;

            if (pkt.RootActorId != Guid.Empty && Level.FindActor(pkt.RootActorId) != null)
                return;

            Actor[] spawned = Actor.FromBytes(pkt.ActorBytes);
            if (spawned == null || spawned.Length == 0)
                return;

            Actor root = spawned[0];
            if (root == null)
                return;

            Actor parent = ResolveParentActor(pkt.ParentId);
            if (parent != null)
                root.SetParent(parent, false, false);

            root.OrderInParent = pkt.OrderInParent;

            if (pkt.PrefabId != Guid.Empty)
                root.LinkPrefab(pkt.PrefabId, pkt.PrefabObjectId);

            MarkSceneAndInspector(root.Scene);
        }

        private static void ApplyActorDeleted(ActorDeletedPacket pkt)
        {
            if (pkt.ActorIds == null)
                return;

            for (int i = 0; i < pkt.ActorIds.Length; i++)
            {
                Actor actor = Level.FindActor(pkt.ActorIds[i]);
                if (actor == null || actor is Scene)
                    continue;

                Scene scene = actor.Scene;
                FlaxEngine.Object.Destroy(ref actor);
                MarkSceneAndInspector(scene);
            }

            Scripting.FlushRemovedObjects();
        }

        private static void ApplyActorTransform(ActorTransformPacket pkt)
        {
            if (pkt.ActorIds == null || pkt.LocalTransforms == null)
                return;

            int count = Math.Min(pkt.ActorIds.Length, pkt.LocalTransforms.Length);
            for (int i = 0; i < count; i++)
            {
                Actor actor = Level.FindActor(pkt.ActorIds[i]);
                if (actor == null)
                    continue;

                actor.LocalTransform = FlaxSerializationBridge.ToFlaxTransform(pkt.LocalTransforms[i]);
                if (pkt.IsFinal && actor.Scene != null)
                    Editor.Instance.Scene.MarkSceneEdited(actor.Scene);
            }

            if (pkt.IsFinal)
                Editor.Instance.Windows.PropertiesWin?.Presenter?.BuildLayoutOnUpdate();
        }

        private static void ApplyActorParentChanged(ActorParentChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            Actor newParent = ResolveParentActor(pkt.NewParentId);
            if (newParent != null)
                actor.SetParent(newParent, false, false);
            actor.OrderInParent = pkt.NewOrderInParent;
            actor.LocalTransform = FlaxSerializationBridge.ToFlaxTransform(pkt.LocalTransform);
            MarkSceneAndInspector(actor.Scene);
        }

        private static void ApplyActorOrderChanged(ActorOrderChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            actor.OrderInParent = pkt.OrderInParent;
            MarkSceneAndInspector(actor.Scene);
        }

        private static void ApplyActorNameChanged(ActorNameChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            actor.Name = pkt.Name ?? string.Empty;
            MarkSceneAndInspector(actor.Scene);
        }

        private static void ApplyActorActiveChanged(ActorActiveChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            actor.IsActive = pkt.IsActive;
            MarkSceneAndInspector(actor.Scene);
        }

        private static void ApplyActorProperties(ActorPropertiesPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId) ?? (Actor)Level.FindScene(pkt.ActorId);
            if (actor == null)
                return;

            if (pkt.IsPartialPatch)
            {
                if (!string.IsNullOrEmpty(pkt.ActorJson))
                {
                    actor.FromJson(pkt.ActorJson);
                    try
                    {
                        if (JObject.Parse(pkt.ActorJson).ContainsKey("Name"))
                        {
                            ActorNode node = Editor.Instance.Scene.GetActorNode(actor);
                            node?.TreeNode?.UpdateText();
                        }
                    }
                    catch
                    {
                        // Ignore malformed partial JSON check; FromJson already ran.
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(pkt.ActorJson))
                    actor.FromJson(pkt.ActorJson);

                if (!(actor is Scene))
                {
                    actor.Name = pkt.Name ?? actor.Name;
                    actor.IsActive = pkt.IsActive;
                    actor.LocalTransform = FlaxSerializationBridge.ToFlaxTransform(pkt.LocalTransform);
                }
            }

            MarkSceneAndInspector(actor is Scene sceneActor ? sceneActor : actor.Scene);
        }

        private static void ApplyScriptAdded(ScriptAddedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null)
                return;

            Guid scriptId = pkt.ScriptId;
            Script script = scriptId != Guid.Empty ? FlaxEngine.Object.TryFind<Script>(ref scriptId) : null;

            if (script == null && !string.IsNullOrEmpty(pkt.ScriptTypeName))
            {
                var scriptType = TypeUtils.GetType(pkt.ScriptTypeName);
                if (scriptType != FlaxEditor.Scripting.ScriptType.Null)
                    script = scriptType.CreateInstance() as Script;

                if (script == null)
                {
                    Type managedType = TypeUtils.GetManagedType(pkt.ScriptTypeName);
                    if (managedType != null)
                        script = FlaxEngine.Object.New(managedType) as Script;
                }

                if (script != null && scriptId != Guid.Empty)
                    FlaxSerializationBridge.TrySetObjectId(script, scriptId);
            }

            if (script == null)
                return;

            if (!string.IsNullOrEmpty(pkt.ScriptJson))
                JsonSerializer.Deserialize(script, pkt.ScriptJson);

            if (script.Parent != actor)
                script.Parent = actor;

            script.Enabled = pkt.Enabled;
            script.OrderInParent = pkt.OrderInParent;

            if (pkt.PrefabId != Guid.Empty)
                script.LinkPrefab(pkt.PrefabId, pkt.PrefabObjectId);

            MarkSceneAndInspector(actor.Scene);
        }

        private static void ApplyScriptRemoved(ScriptRemovedPacket pkt)
        {
            Guid scriptId = pkt.ScriptId;
            Script script = FlaxEngine.Object.TryFind<Script>(ref scriptId);
            if (script == null)
                return;

            Scene scene = script.Actor?.Scene;
            FlaxEngine.Object.Destroy(ref script);
            Scripting.FlushRemovedObjects();
            MarkSceneAndInspector(scene);
        }

        private static void ApplyScriptProperties(ScriptPropertiesPacket pkt)
        {
            Guid scriptId = pkt.ScriptId;
            Script script = FlaxEngine.Object.TryFind<Script>(ref scriptId);
            if (script == null)
                return;

            if (!string.IsNullOrEmpty(pkt.ScriptJson))
                JsonSerializer.Deserialize(script, pkt.ScriptJson);

            if (!pkt.IsPartialPatch)
            {
                script.Enabled = pkt.Enabled;
                script.OrderInParent = pkt.OrderInParent;
            }

            MarkSceneAndInspector(script.Actor?.Scene);
        }

        private static void ApplySceneLifecycle(SceneLifecyclePacket pkt)
        {
            if (pkt.IsOpened)
            {
                if (pkt.SceneId != Guid.Empty && Level.FindScene(pkt.SceneId) != null)
                    return;

                byte[] bytes = pkt.Scene?.SceneBytes;
                if (bytes == null || bytes.Length == 0)
                    return;

                Level.LoadSceneFromBytes(bytes);
                Editor.Instance.Windows.PropertiesWin?.Presenter?.BuildLayoutOnUpdate();
            }
            else
            {
                if (pkt.SceneId == Guid.Empty)
                    return;

                Scene scene = Level.FindScene(pkt.SceneId);
                if (scene == null)
                    return;

                Level.UnloadScene(scene);
                Scripting.FlushRemovedObjects();
                Editor.Instance.Windows.PropertiesWin?.Presenter?.BuildLayoutOnUpdate();
            }
        }

        private static void ApplyActorPrefabLink(ActorPrefabLinkPacket pkt)
        {
            if (pkt.ActorIds == null)
                return;

            for (int i = 0; i < pkt.ActorIds.Length; i++)
            {
                Actor actor = Level.FindActor(pkt.ActorIds[i]);
                if (actor == null)
                    continue;

                if (pkt.IsLinked && pkt.PrefabIds != null && i < pkt.PrefabIds.Length && pkt.PrefabIds[i] != Guid.Empty)
                {
                    Guid prefabObjId = pkt.PrefabObjectIds != null && i < pkt.PrefabObjectIds.Length
                        ? pkt.PrefabObjectIds[i]
                        : Guid.Empty;
                    actor.LinkPrefab(pkt.PrefabIds[i], prefabObjId);
                }
                else
                {
                    actor.BreakPrefabLink();
                }

                MarkSceneAndInspector(actor.Scene);
            }
        }

        private static void MarkSceneAndInspector(Scene scene)
        {
            if (scene != null)
                Editor.Instance.Scene.MarkSceneEdited(scene);

            Editor.Instance.Windows.PropertiesWin?.Presenter?.BuildLayoutOnUpdate();
        }

        #endregion
    }
}
