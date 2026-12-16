using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FlaxCollaborate.Networking;
using FlaxCollaborate.Protocol;
using FlaxEditor;
using FlaxEditor.CustomEditors;
using FlaxEditor.Gizmo;
using FlaxEditor.SceneGraph;
using FlaxEditor.SceneGraph.Actors;
using FlaxEditor.SceneGraph.GUI;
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
        private const long LiveInspectorIntervalMs = 100; // ~10 Hz
        private const int MaxJsonCacheEntries = 512;

        private static readonly MethodInfo _onSplineEditedMethod =
            typeof(SplineNode).GetMethod("OnSplineEdited", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static readonly MethodInfo _cacheTextColorMethod =
            typeof(ActorTreeNode).GetMethod("CacheTextColor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private ICollaborateSession _session;
        private bool _attached;
        private bool _isApplyingRemote;
        private bool _wasInPlayMode;
        private bool _pendingInspectorSync;

        private readonly HashSet<Actor> _pendingCreatedActors = new HashSet<Actor>();
        private readonly HashSet<Guid> _pendingDeletedActors = new HashSet<Guid>();
        private readonly HashSet<Actor> _pendingDeferredParentChanges = new HashSet<Actor>();
        private readonly Queue<Packet> _playModeBacklog = new Queue<Packet>();

        private readonly Dictionary<Actor, Transform> _lockedDragRevertTransforms = new Dictionary<Actor, Transform>();
        private readonly List<Guid> _acquiredDragLocks = new List<Guid>();
        private readonly List<MissingAssetRecord> _trackedMissingAssets = new List<MissingAssetRecord>();
        private readonly Dictionary<Guid, string> _lastSyncedActorJson = new Dictionary<Guid, string>();
        private readonly Dictionary<Guid, string> _lastSyncedScriptJson = new Dictionary<Guid, string>();
        private long _lastTransformBroadcastMs;
        private long _lastInspectorBroadcastMs;
        private long _lastChildNodeBroadcastMs;

        private TransformGizmo _hookedGizmo;
        private CustomEditorPresenter _hookedPresenter;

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
            _pendingDeferredParentChanges.Count == 0 &&
            !_pendingInspectorSync &&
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

            HookPropertiesPresenter();
            SeedSelectedInspectorJsonCache();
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

            UnhookPropertiesPresenter();
            UnhookTransformGizmo();

            _pendingCreatedActors.Clear();
            _pendingDeletedActors.Clear();
            _pendingDeferredParentChanges.Clear();
            _playModeBacklog.Clear();
            _lockedDragRevertTransforms.Clear();
            _acquiredDragLocks.Clear();
            _trackedMissingAssets.Clear();
            _lastSyncedActorJson.Clear();
            _lastSyncedScriptJson.Clear();
            _pendingInspectorSync = false;
            _session = null;
        }

        private void HookPropertiesPresenter()
        {
            var presenter = Editor.Instance?.Windows?.PropertiesWin?.Presenter;
            if (presenter == null || presenter == _hookedPresenter)
                return;

            UnhookPropertiesPresenter();
            _hookedPresenter = presenter;
            _hookedPresenter.Modified += OnPresenterModified;
        }

        private void UnhookPropertiesPresenter()
        {
            if (_hookedPresenter == null)
                return;

            _hookedPresenter.Modified -= OnPresenterModified;
            _hookedPresenter = null;
        }

        private void TrimJsonCachesIfNeeded()
        {
            if (_lastSyncedActorJson.Count > MaxJsonCacheEntries)
                _lastSyncedActorJson.Clear();
            if (_lastSyncedScriptJson.Count > MaxJsonCacheEntries)
                _lastSyncedScriptJson.Clear();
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

        private bool IsPendingCreatedOrDescendant(Actor actor)
        {
            Actor cur = actor;
            while (cur != null && !(cur is Scene))
            {
                if (_pendingCreatedActors.Contains(cur))
                    return true;
                cur = cur.Parent;
            }
            return false;
        }

        private void OnActorDeleted(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene)
                return;

            _lastSyncedActorJson.Remove(actor.ID);
            _pendingDeferredParentChanges.Remove(actor);
            Script[] scripts = actor.Scripts;
            if (scripts != null)
            {
                for (int i = 0; i < scripts.Length; i++)
                {
                    if (scripts[i] != null)
                        _lastSyncedScriptJson.Remove(scripts[i].ID);
                }
            }

            if (!_pendingCreatedActors.Remove(actor))
                _pendingDeletedActors.Add(actor.ID);
        }

        private void OnLateUpdate()
        {
            if (ShouldIgnoreLocalEvents())
                return;

            if (_hookedPresenter == null)
                HookPropertiesPresenter();
            if (_hookedGizmo == null)
                HookTransformGizmo();

            if (_pendingDeletedActors.Count > 0 && _pendingDeferredParentChanges.Count > 0)
            {
                foreach (Actor child in _pendingDeferredParentChanges)
                {
                    if (child == null || !child || child is Scene || _pendingDeletedActors.Contains(child.ID) || child.Scene == null)
                        continue;

                    _session.SendPacket(new ActorParentChangedPacket
                    {
                        ActorId = child.ID,
                        NewParentId = child.Scene.ID,
                        NewOrderInParent = child.OrderInParent,
                        LocalTransform = FlaxSerializationBridge.ToNet(child.LocalTransform)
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

            HashSet<Actor> createdSet = null;
            if (_pendingCreatedActors.Count > 0)
            {
                createdSet = new HashSet<Actor>(_pendingCreatedActors);
                var roots = FilterTopLevelActors(_pendingCreatedActors);
                _pendingCreatedActors.Clear();

                var detached = new List<(Actor Child, Actor OrigParent, int OrigOrder, Transform OrigLocalTransform)>();
                for (int i = 0; i < roots.Count; i++)
                {
                    Actor root = roots[i];
                    if (root == null || !root || root is Scene)
                        continue;

                    detached.Clear();
                    if (_pendingDeferredParentChanges.Count > 0)
                    {
                        foreach (Actor child in _pendingDeferredParentChanges)
                        {
                            if (child == null || !child || child is Scene || createdSet.Contains(child))
                                continue;

                            bool isUnderRoot = false;
                            Actor p = child.Parent;
                            while (p != null && !(p is Scene))
                            {
                                if (p == root)
                                {
                                    isUnderRoot = true;
                                    break;
                                }
                                p = p.Parent;
                            }

                            if (isUnderRoot)
                                detached.Add((child, child.Parent, child.OrderInParent, child.LocalTransform));
                        }
                    }

                    byte[] bytes = null;
                    if (detached.Count > 0)
                    {
                        bool prevApplying = _isApplyingRemote;
                        _isApplyingRemote = true;
                        try
                        {
                            for (int d = 0; d < detached.Count; d++)
                                detached[d].Child.SetParent(root.Parent, false, false);

                            bytes = Actor.ToBytes(new[] { root });
                        }
                        finally
                        {
                            for (int d = detached.Count - 1; d >= 0; d--)
                            {
                                var item = detached[d];
                                if (item.Child != null && item.Child && item.OrigParent != null && item.OrigParent)
                                {
                                    item.Child.SetParent(item.OrigParent, false, false);
                                    item.Child.OrderInParent = item.OrigOrder;
                                    item.Child.LocalTransform = item.OrigLocalTransform;
                                }
                            }
                            _isApplyingRemote = prevApplying;
                        }
                    }
                    else
                    {
                        bytes = Actor.ToBytes(new[] { root });
                    }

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

            if (_pendingDeferredParentChanges.Count > 0)
            {
                foreach (Actor actor in _pendingDeferredParentChanges)
                {
                    if (actor == null || !actor || actor is Scene ||
                        _pendingDeletedActors.Contains(actor.ID) ||
                        (createdSet != null && createdSet.Contains(actor)))
                        continue;

                    Guid newParentId = actor.Parent != null ? actor.Parent.ID : Guid.Empty;
                    _session.SendPacket(new ActorParentChangedPacket
                    {
                        ActorId = actor.ID,
                        NewParentId = newParentId,
                        NewOrderInParent = actor.OrderInParent,
                        LocalTransform = FlaxSerializationBridge.ToNet(actor.LocalTransform)
                    });
                }
                _pendingDeferredParentChanges.Clear();
            }

            if (_pendingInspectorSync)
            {
                long now = Environment.TickCount64;
                if (now - _lastInspectorBroadcastMs >= LiveInspectorIntervalMs)
                {
                    _pendingInspectorSync = false;
                    _lastInspectorBroadcastMs = now;
                    BroadcastInspectorSelection();
                }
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

            if (IsPendingCreatedOrDescendant(actor.Parent))
            {
                _pendingDeferredParentChanges.Add(actor);
                return;
            }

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
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene ||
                IsPendingCreatedOrDescendant(actor) || _pendingDeferredParentChanges.Contains(actor))
                return;

            _session.SendPacket(new ActorOrderChangedPacket
            {
                ActorId = actor.ID,
                OrderInParent = actor.OrderInParent
            });
        }

        private void OnActorNameChanged(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || IsPendingCreatedOrDescendant(actor))
                return;

            _session.SendPacket(new ActorNameChangedPacket
            {
                ActorId = actor.ID,
                Name = actor.Name ?? string.Empty
            });
        }

        private void OnActorActiveChanged(Actor actor)
        {
            if (ShouldIgnoreLocalEvents() || actor == null || actor is Scene || IsPendingCreatedOrDescendant(actor))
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

        private void OnPresenterModified()
        {
            if (ShouldIgnoreLocalEvents())
                return;

            _pendingInspectorSync = true;
        }

        private void BroadcastInspectorSelection()
        {
            var selection = (_hookedPresenter ?? Editor.Instance?.Windows?.PropertiesWin?.Presenter)?.Selection;
            if (selection == null || selection.Count == 0)
                return;

            var visitedActors = new HashSet<Guid>();
            var visitedScripts = new HashSet<Guid>();
            for (int i = 0; i < selection.Count; i++)
            {
                if (!TryResolveSceneObject(selection[i], out Actor actor, out Script script))
                    continue;

                if (actor != null && actor && !IsPendingCreatedOrDescendant(actor) && visitedActors.Add(actor.ID))
                {
                    if (!(actor is Terrain) && !(actor is Foliage))
                        BroadcastActorPropertiesFromDiffCache(actor);

                    Script[] scripts = actor.Scripts;
                    if (scripts != null)
                    {
                        for (int j = 0; j < scripts.Length; j++)
                        {
                            Script s = scripts[j];
                            if (s != null && s && s.Actor != null && visitedScripts.Add(s.ID))
                                BroadcastScriptPropertiesFromDiffCache(s);
                        }
                    }
                }
                else if (script != null && script && script.Actor != null && !IsPendingCreatedOrDescendant(script.Actor) && visitedScripts.Add(script.ID))
                {
                    BroadcastScriptPropertiesFromDiffCache(script);
                }
            }
        }

        private void SeedSelectedInspectorJsonCache()
        {
            var presenterSelection = (_hookedPresenter ?? Editor.Instance?.Windows?.PropertiesWin?.Presenter)?.Selection;
            var sceneSelection = Editor.Instance?.SceneEditing?.Selection;
            SeedJsonCacheFromList(sceneSelection);
            SeedJsonCacheFromList(presenterSelection);
            TrimJsonCachesIfNeeded();
        }

        private void SeedJsonCacheFromList(IList items)
        {
            if (items == null)
                return;

            for (int i = 0; i < items.Count; i++)
            {
                if (!TryResolveSceneObject(items[i], out Actor actor, out Script script))
                    continue;

                if (actor != null && actor && !IsPendingCreatedOrDescendant(actor))
                {
                    if (!(actor is Terrain) && !(actor is Foliage) && !_lastSyncedActorJson.ContainsKey(actor.ID))
                        _lastSyncedActorJson[actor.ID] = actor.ToJson();

                    Script[] scripts = actor.Scripts;
                    if (scripts != null)
                    {
                        for (int j = 0; j < scripts.Length; j++)
                        {
                            Script s = scripts[j];
                            if (s != null && s && !_lastSyncedScriptJson.ContainsKey(s.ID))
                                _lastSyncedScriptJson[s.ID] = JsonSerializer.Serialize(s);
                        }
                    }
                }
                else if (script != null && script && script.Actor != null && !IsPendingCreatedOrDescendant(script.Actor))
                {
                    if (!_lastSyncedScriptJson.ContainsKey(script.ID))
                        _lastSyncedScriptJson[script.ID] = JsonSerializer.Serialize(script);
                }
            }
        }

        private void BroadcastActorPropertiesFromDiffCache(Actor actor)
        {
            string fullJson = actor.ToJson();
            bool isPartial = false;
            string patchJson = fullJson;

            if (_lastSyncedActorJson.TryGetValue(actor.ID, out string prevJson))
            {
                if (string.Equals(prevJson, fullJson, StringComparison.Ordinal))
                    return;

                patchJson = BuildJsonObjectDiff(prevJson, fullJson, out isPartial, out bool hasChanges);
                if (!hasChanges)
                {
                    _lastSyncedActorJson[actor.ID] = fullJson;
                    TrimJsonCachesIfNeeded();
                    return;
                }
            }

            _lastSyncedActorJson[actor.ID] = fullJson;
            TrimJsonCachesIfNeeded();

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

        private void BroadcastScriptPropertiesFromDiffCache(Script script)
        {
            string fullJson = JsonSerializer.Serialize(script);
            bool isPartial = false;
            string patchJson = fullJson;

            if (_lastSyncedScriptJson.TryGetValue(script.ID, out string prevJson))
            {
                if (string.Equals(prevJson, fullJson, StringComparison.Ordinal))
                    return;

                patchJson = BuildJsonObjectDiff(prevJson, fullJson, out isPartial, out bool hasChanges);
                if (!hasChanges)
                {
                    _lastSyncedScriptJson[script.ID] = fullJson;
                    TrimJsonCachesIfNeeded();
                    return;
                }
            }

            _lastSyncedScriptJson[script.ID] = fullJson;
            TrimJsonCachesIfNeeded();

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

        private static string BuildJsonObjectDiff(string prevJson, string fullJson, out bool isPartial, out bool hasChanges)
        {
            isPartial = false;
            hasChanges = true;
            if (string.IsNullOrEmpty(prevJson) || string.IsNullOrEmpty(fullJson))
                return fullJson;

            try
            {
                JObject prev = JObject.Parse(prevJson);
                JObject curr = JObject.Parse(fullJson);

                foreach (JProperty p in prev.Properties())
                {
                    if (!curr.ContainsKey(p.Name))
                        return fullJson;
                }

                var patch = new JObject();
                foreach (JProperty p in curr.Properties())
                {
                    if (!prev.TryGetValue(p.Name, StringComparison.Ordinal, out JToken oldVal) || !JToken.DeepEquals(oldVal, p.Value))
                        patch[p.Name] = p.Value;
                }

                if (patch.Count == 0)
                {
                    hasChanges = false;
                    return null;
                }

                isPartial = true;
                return patch.ToString(Newtonsoft.Json.Formatting.None);
            }
            catch
            {
                isPartial = false;
                hasChanges = true;
                return fullJson;
            }
        }

        private void OnSelectionChanged()
        {
            if (_session == null || !_session.IsRunning || IsInPlayMode())
                return;

            SeedSelectedInspectorJsonCache();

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
            var seen = new HashSet<Guid>();
            var selectedParents = _hookedGizmo.SelectedParents;
            for (int i = 0; i < selectedParents.Count; i++)
            {
                if (!TryResolveSceneObject(selectedParents[i], out Actor actor, out _) || actor == null || !actor || actor is Scene)
                    continue;
                if (!seen.Add(actor.ID))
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
            var seen = new HashSet<Guid>();
            HashSet<Actor> childOwners = null;

            for (int i = 0; i < selectedParents.Count; i++)
            {
                SceneGraphNode node = selectedParents[i];
                if (node is ActorChildNode || node is FoliageInstanceNode)
                {
                    if (!TryResolveSceneObject(node, out Actor owner, out _) ||
                        owner == null || !owner || owner is Scene ||
                        _lockedDragRevertTransforms.ContainsKey(owner))
                        continue;

                    if (owner is Foliage && !isFinal)
                        continue;

                    childOwners ??= new HashSet<Actor>();
                    childOwners.Add(owner);
                    continue;
                }

                if (!TryResolveSceneObject(node, out Actor actor, out _) ||
                    actor == null || !actor || actor is Scene ||
                    !seen.Add(actor.ID) ||
                    _lockedDragRevertTransforms.ContainsKey(actor))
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

            if (childOwners != null && childOwners.Count > 0)
            {
                long now = Environment.TickCount64;
                if (isFinal || (now - _lastChildNodeBroadcastMs >= LiveInspectorIntervalMs))
                {
                    _lastChildNodeBroadcastMs = now;
                    foreach (Actor owner in childOwners)
                        BroadcastActorProperties(owner);
                }
            }
        }

        #endregion

        #region Undo / Redo Diff Broadcasting

        private void OnUndoActionChanged(IUndoAction action)
        {
            if (ShouldIgnoreLocalEvents() || action == null)
                return;

            BroadcastUndoAction(action);
            _pendingInspectorSync = false;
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
                var seenTransformActors = new HashSet<Guid>();
                var seenChildEditActors = new HashSet<Guid>();

                for (int i = 0; i < selection.Length; i++)
                {
                    var node = selection[i];
                    if (node == null)
                        continue;

                    if (!TryResolveSceneObject(node, out Actor actor, out _) || actor == null || !actor || actor is Scene)
                        continue;

                    if (node is ActorNode)
                    {
                        if (seenTransformActors.Add(actor.ID))
                        {
                            ids.Add(actor.ID);
                            transforms.Add(FlaxSerializationBridge.ToNet(actor.LocalTransform));
                        }
                    }
                    else if (seenChildEditActors.Add(actor.ID))
                    {
                        BroadcastActorProperties(actor);
                    }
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
                var prepared = objAction.PrepareData();
                object target = prepared.TargetInstance ?? objAction.Data.Instance.Value ?? objAction.Target;
                if (TryResolveSceneObject(target, out Actor actor, out Script script))
                {
                    if (actor != null && actor && !IsPendingCreatedOrDescendant(actor))
                    {
                        BroadcastActorProperties(actor, prepared.Diff);
                    }
                    else if (script != null && script && script.Actor != null && !IsPendingCreatedOrDescendant(script.Actor))
                    {
                        BroadcastScriptProperties(script, prepared.Diff);
                    }
                }
                return;
            }

            string fullName = action.GetType().FullName;
            switch (fullName)
            {
                case "FlaxEditor.Actions.AddRemoveScript":
                    HandleAddRemoveScriptUndo(action);
                    break;
                case "FlaxEditor.Actions.ChangeScriptAction":
                    HandleChangeScriptUndo(action);
                    break;
                case "FlaxEditor.Actions.BreakPrefabLinkAction":
                    HandleBreakPrefabLinkUndo(action);
                    break;
                case "FlaxEditor.Actions.ParentActorsAction":
                    HandleParentActorsPrefabUndo(action);
                    break;
                case "FlaxEditor.Actions.EditSplineAction":
                    HandleActorIdFieldUndo(action, "_splineId");
                    break;
                case "FlaxEditor.SceneGraph.Actors.SplineNode+SplinePointNode+DuplicateUndoAction":
                    HandleActorIdFieldUndo(action, "SplineId");
                    break;
                case "FlaxEditor.Tools.Foliage.Undo.EditFoliageAction":
                case "FlaxEditor.Tools.Foliage.Undo.EditInstanceAction":
                case "FlaxEditor.Tools.Foliage.Undo.DeleteInstanceAction":
                    HandleActorIdFieldUndo(action, "_foliageId");
                    break;
                case "FlaxEditor.Tools.Terrain.EditTerrainGizmo+AddPatchAction":
                case "FlaxEditor.Tools.Terrain.EditTab+DeletePatchAction":
                    HandleTerrainPatchActionUndo(action);
                    break;
                case "FlaxEditor.Tools.Terrain.EditTab+EditChunkMaterialAction":
                    HandleEditChunkMaterialUndo(action);
                    break;
                case "FlaxEditor.Tools.EditModelVertexColorsAction":
                case "FlaxEngine.Tools.EditClothPaintAction":
                    HandleActorIdFieldUndo(action, "_actorId");
                    break;
                case "FlaxEditor.Windows.RenameWindow+RenameUndoAction":
                    HandleRenameUndo(action);
                    break;
                default:
                    if (HasBaseTypeNamed(action.GetType(), "FlaxEditor.Tools.Terrain.Undo.EditTerrainMapAction"))
                        HandleEditTerrainMapUndo(action);
                    break;
            }
        }

        private static bool HasBaseTypeNamed(Type type, string baseFullName)
        {
            while (type != null)
            {
                if (type.FullName == baseFullName)
                    return true;
                type = type.BaseType;
            }
            return false;
        }

        private void BroadcastActorProperties(Actor actor, FlaxEditor.Utilities.MemberComparison[] diff = null, string fullJson = null)
        {
            if (actor == null || !actor)
                return;

            string json = fullJson ?? actor.ToJson();
            if (!(actor is Terrain) && !(actor is Foliage))
            {
                _lastSyncedActorJson[actor.ID] = json;
                TrimJsonCachesIfNeeded();
            }

            bool isPartial = false;
            string patchJson = diff != null
                ? BuildPartialJsonPatch(diff, json, out isPartial)
                : json;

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

        private void BroadcastScriptProperties(Script script, FlaxEditor.Utilities.MemberComparison[] diff = null, string fullJson = null)
        {
            if (script == null || !script || script.Actor == null)
                return;

            string json = fullJson ?? JsonSerializer.Serialize(script);
            _lastSyncedScriptJson[script.ID] = json;
            TrimJsonCachesIfNeeded();

            bool isPartial = false;
            string patchJson = diff != null
                ? BuildPartialJsonPatch(diff, json, out isPartial)
                : json;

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

        private static bool TryResolveSceneObject(object obj, out Actor actor, out Script script)
        {
            actor = null;
            script = null;
            if (obj == null)
                return false;

            if (obj is Actor a)
            {
                if (a != null && a)
                {
                    actor = a;
                    return true;
                }
                return false;
            }

            if (obj is Script s)
            {
                if (s != null && s && s.Actor != null)
                {
                    script = s;
                    return true;
                }
                return false;
            }

            if (obj is ActorNode actorNode)
            {
                if (actorNode.Actor != null && actorNode.Actor)
                {
                    actor = actorNode.Actor;
                    return true;
                }
                return false;
            }

            if (obj is FoliageInstanceNode foliageNode)
            {
                if (foliageNode.Actor != null && foliageNode.Actor)
                {
                    actor = foliageNode.Actor;
                    return true;
                }
                return false;
            }

            if (obj is SceneGraphNode sgNode)
            {
                object editable = sgNode.EditableObject;
                if (editable != null && !ReferenceEquals(editable, sgNode) && TryResolveSceneObject(editable, out actor, out script))
                    return true;

                object undoObj = sgNode.UndoRecordObject;
                if (undoObj != null && !ReferenceEquals(undoObj, sgNode) && TryResolveSceneObject(undoObj, out actor, out script))
                    return true;

                Actor found = Level.FindActor(sgNode.ID) ?? (Actor)Level.FindScene(sgNode.ID);
                if (found != null && found)
                {
                    actor = found;
                    return true;
                }

                SceneGraphNode cur = sgNode.ParentNode;
                while (cur != null)
                {
                    if (cur is ActorNode parentActorNode && parentActorNode.Actor != null && parentActorNode.Actor)
                    {
                        actor = parentActorNode.Actor;
                        return true;
                    }
                    cur = cur.ParentNode;
                }
                return false;
            }

            if (obj is Guid id && id != Guid.Empty)
            {
                Actor foundActor = Level.FindActor(id) ?? (Actor)Level.FindScene(id);
                if (foundActor != null && foundActor)
                {
                    actor = foundActor;
                    return true;
                }

                Script foundScript = FlaxEngine.Object.TryFind<Script>(ref id);
                if (foundScript != null && foundScript && foundScript.Actor != null)
                {
                    script = foundScript;
                    return true;
                }
            }

            return false;
        }

        private void HandleActorIdFieldUndo(IUndoAction action, params string[] fieldNames)
        {
            Guid actorId = Guid.Empty;
            for (int i = 0; i < fieldNames.Length; i++)
            {
                if (TryGetPrivateField(action, fieldNames[i], out actorId) && actorId != Guid.Empty)
                    break;
            }

            if (actorId == Guid.Empty)
                return;

            Actor actor = Level.FindActor(actorId);
            if (actor == null || !actor || IsPendingCreatedOrDescendant(actor))
                return;

            BroadcastActorProperties(actor);
        }

        private void HandleEditTerrainMapUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_terrain", out Guid terrainId) || terrainId == Guid.Empty)
                return;

            Terrain terrain = Level.FindActor(terrainId) as Terrain;
            if (terrain == null || !terrain)
                return;

            if (!TryGetPrivateField(action, "_patches", out IEnumerable patches) || patches == null)
                return;

            var seen = new HashSet<(int, int)>();
            foreach (object patchObj in patches)
            {
                if (!TryGetPrivateField(patchObj, "PatchCoord", out Int2 coord))
                    continue;
                if (!seen.Add((coord.X, coord.Y)))
                    continue;

                if (terrain.HasPatch(ref coord))
                {
                    string data = TerrainTools.SerializePatch(terrain, ref coord);
                    _session.SendPacket(new TerrainPatchPacket
                    {
                        TerrainId = terrainId,
                        Action = TerrainPatchAction.AddOrUpdatePatch,
                        PatchX = coord.X,
                        PatchZ = coord.Y,
                        PatchData = data
                    });
                }
                else
                {
                    _session.SendPacket(new TerrainPatchPacket
                    {
                        TerrainId = terrainId,
                        Action = TerrainPatchAction.DeletePatch,
                        PatchX = coord.X,
                        PatchZ = coord.Y
                    });
                }
            }
        }

        private void HandleTerrainPatchActionUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_terrainId", out Guid terrainId) || terrainId == Guid.Empty)
                return;
            if (!TryGetPrivateField(action, "_patchCoord", out Int2 coord))
                return;

            Terrain terrain = Level.FindActor(terrainId) as Terrain;
            if (terrain == null || !terrain)
                return;

            if (terrain.HasPatch(ref coord))
            {
                string data = TerrainTools.SerializePatch(terrain, ref coord);
                _session.SendPacket(new TerrainPatchPacket
                {
                    TerrainId = terrainId,
                    Action = TerrainPatchAction.AddOrUpdatePatch,
                    PatchX = coord.X,
                    PatchZ = coord.Y,
                    PatchData = data
                });
            }
            else
            {
                _session.SendPacket(new TerrainPatchPacket
                {
                    TerrainId = terrainId,
                    Action = TerrainPatchAction.DeletePatch,
                    PatchX = coord.X,
                    PatchZ = coord.Y
                });
            }
        }

        private void HandleEditChunkMaterialUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_terrainId", out Guid terrainId) || terrainId == Guid.Empty)
                return;
            if (!TryGetPrivateField(action, "_patchCoord", out Int2 patchCoord))
                return;
            if (!TryGetPrivateField(action, "_chunkCoord", out Int2 chunkCoord))
                return;

            Terrain terrain = Level.FindActor(terrainId) as Terrain;
            if (terrain == null || !terrain)
                return;

            MaterialBase mat = terrain.GetChunkOverrideMaterial(ref patchCoord, ref chunkCoord);
            _session.SendPacket(new TerrainPatchPacket
            {
                TerrainId = terrainId,
                Action = TerrainPatchAction.SetChunkMaterial,
                PatchX = patchCoord.X,
                PatchZ = patchCoord.Y,
                ChunkX = chunkCoord.X,
                ChunkZ = chunkCoord.Y,
                MaterialId = mat != null ? mat.ID : Guid.Empty
            });
        }

        private void HandleRenameUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "ActorsToRename", out Actor[] actors) || actors == null)
                return;

            for (int i = 0; i < actors.Length; i++)
            {
                Actor actor = actors[i];
                if (actor == null || !actor || actor is Scene || IsPendingCreatedOrDescendant(actor))
                    continue;

                _session.SendPacket(new ActorNameChangedPacket
                {
                    ActorId = actor.ID,
                    Name = actor.Name ?? string.Empty
                });
            }
        }

        private static string MapMemberToJsonKey(string memberName)
        {
            switch (memberName)
            {
                case "Entries":
                    return "Buffer";
                case "LocalPosition":
                case "Position":
                case "LocalOrientation":
                case "Orientation":
                case "LocalScale":
                case "Scale":
                case "LocalTransform":
                case "EulerAngles":
                case "LocalEulerAngles":
                case "Direction":
                    return "Transform";
                default:
                    return memberName;
            }
        }

        private static string BuildPartialJsonPatch(FlaxEditor.Utilities.MemberComparison[] diff, string fullJson, out bool isPartial)
        {
            isPartial = false;
            if (string.IsNullOrEmpty(fullJson) || diff == null)
                return fullJson;

            try
            {
                var modifiedTopLevel = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in diff)
                {
                    string path = item.MemberPath.Path;
                    if (string.IsNullOrEmpty(path))
                        return fullJson;

                    int dotIdx = path.IndexOf('.');
                    int bracketIdx = path.IndexOf('[');
                    int splitIdx = dotIdx >= 0 && bracketIdx >= 0
                        ? Math.Min(dotIdx, bracketIdx)
                        : Math.Max(dotIdx, bracketIdx);
                    string topLevel = splitIdx >= 0 ? path.Substring(0, splitIdx) : path;
                    if (string.IsNullOrEmpty(topLevel))
                        return fullJson;
                    modifiedTopLevel.Add(MapMemberToJsonKey(topLevel));
                }

                if (modifiedTopLevel.Count == 0)
                    return fullJson;

                JObject source = JObject.Parse(fullJson);
                var patch = new JObject();
                foreach (string key in modifiedTopLevel)
                {
                    if (!source.TryGetValue(key, StringComparison.Ordinal, out JToken value))
                        return fullJson;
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
                if (IsPendingCreatedOrDescendant(liveScript.Actor))
                    return;

                string scriptJson = JsonSerializer.Serialize(liveScript);
                _lastSyncedScriptJson[liveScript.ID] = scriptJson;
                TrimJsonCachesIfNeeded();

                _session.SendPacket(new ScriptAddedPacket
                {
                    ActorId = liveScript.Actor.ID,
                    ScriptId = liveScript.ID,
                    ScriptTypeName = liveScript.TypeName,
                    Enabled = liveScript.Enabled,
                    OrderInParent = liveScript.OrderInParent,
                    PrefabId = liveScript.PrefabID,
                    PrefabObjectId = liveScript.PrefabObjectID,
                    ScriptJson = scriptJson
                });
            }
            else
            {
                _lastSyncedScriptJson.Remove(scriptId);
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
                string scriptJson = JsonSerializer.Serialize(liveScript);
                _lastSyncedScriptJson[liveScript.ID] = scriptJson;
                TrimJsonCachesIfNeeded();

                _session.SendPacket(new ScriptPropertiesPacket
                {
                    ActorId = liveScript.Actor.ID,
                    ScriptId = liveScript.ID,
                    Enabled = liveScript.Enabled,
                    OrderInParent = liveScript.OrderInParent,
                    ScriptJson = scriptJson
                });
            }
        }

        private void HandleBreakPrefabLinkUndo(IUndoAction action)
        {
            var uniqueIds = new HashSet<Guid>();
            if (TryGetPrivateField(action, "_actorId", out Guid actorId) && actorId != Guid.Empty)
            {
                Actor root = Level.FindActor(actorId);
                if (root != null && root)
                    CollectPrefabLinkIds(root, uniqueIds);
                else
                    uniqueIds.Add(actorId);
            }

            if (TryGetPrivateField(action, "_items", out IEnumerable items) && items != null)
            {
                foreach (object item in items)
                {
                    if (TryGetPrivateField(item, "ID", out Guid itemId) && itemId != Guid.Empty)
                        uniqueIds.Add(itemId);
                }
            }

            if (uniqueIds.Count == 0)
                return;

            var actorIds = new List<Guid>(uniqueIds.Count);
            var prefabIds = new List<Guid>(uniqueIds.Count);
            var prefabObjIds = new List<Guid>(uniqueIds.Count);
            foreach (Guid rawId in uniqueIds)
            {
                Guid id = rawId;
                SceneObject obj = Level.FindActor(id) ?? (SceneObject)FlaxEngine.Object.TryFind<Script>(ref id);
                if (obj != null && obj)
                {
                    actorIds.Add(obj.ID);
                    prefabIds.Add(obj.PrefabID);
                    prefabObjIds.Add(obj.PrefabObjectID);
                }
            }

            if (actorIds.Count == 0)
                return;

            _session.SendPacket(new ActorPrefabLinkPacket
            {
                ActorIds = actorIds.ToArray(),
                PrefabIds = prefabIds.ToArray(),
                PrefabObjectIds = prefabObjIds.ToArray(),
                IsLinked = prefabIds.Any(p => p != Guid.Empty)
            });
        }

        private void HandleParentActorsPrefabUndo(IUndoAction action)
        {
            if (!TryGetPrivateField(action, "_idsForPrefab", out Guid[] ids) || ids == null || ids.Length == 0)
                return;

            var actorIds = new List<Guid>(ids.Length);
            var prefabIds = new List<Guid>(ids.Length);
            var prefabObjIds = new List<Guid>(ids.Length);
            for (int i = 0; i < ids.Length; i++)
            {
                Guid id = ids[i];
                SceneObject obj = Level.FindActor(id) ?? (SceneObject)FlaxEngine.Object.TryFind<Script>(ref id);
                if (obj != null && obj)
                {
                    actorIds.Add(obj.ID);
                    prefabIds.Add(obj.PrefabID);
                    prefabObjIds.Add(obj.PrefabObjectID);
                }
            }

            if (actorIds.Count == 0)
                return;

            _session.SendPacket(new ActorPrefabLinkPacket
            {
                ActorIds = actorIds.ToArray(),
                PrefabIds = prefabIds.ToArray(),
                PrefabObjectIds = prefabObjIds.ToArray(),
                IsLinked = prefabIds.Any(p => p != Guid.Empty)
            });
        }

        private static void CollectPrefabLinkIds(Actor actor, HashSet<Guid> uniqueIds)
        {
            uniqueIds.Add(actor.ID);

            Script[] scripts = actor.Scripts;
            if (scripts != null)
            {
                for (int i = 0; i < scripts.Length; i++)
                {
                    if (scripts[i] != null && scripts[i])
                        uniqueIds.Add(scripts[i].ID);
                }
            }

            Actor[] children = actor.Children;
            if (children == null)
                return;

            for (int i = 0; i < children.Length; i++)
            {
                if (children[i] != null)
                    CollectPrefabLinkIds(children[i], uniqueIds);
            }
        }

        private static bool TryGetPrivateField<T>(object instance, string fieldName, out T value)
        {
            value = default;
            if (instance == null)
                return false;

            Type type = instance.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField(
                    fieldName,
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (field != null)
                {
                    object raw = field.GetValue(instance);
                    if (raw is T typed)
                    {
                        value = typed;
                        return true;
                    }
                    return false;
                }
                type = type.BaseType;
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
                    _lastSyncedActorJson.Clear();
                    _lastSyncedScriptJson.Clear();
                    _pendingDeferredParentChanges.Clear();
                    _pendingInspectorSync = false;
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
                    case TerrainPatchPacket terrainPatch:
                        ApplyTerrainPatch(terrainPatch);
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
                   packet.Id == PacketId.SceneLifecycle ||
                   packet.Id == PacketId.TerrainPatch;
        }

        private static Actor ResolveParentActor(Guid parentId)
        {
            return Level.FindActor(parentId) ??
                   (Actor)Level.FindScene(parentId) ??
                   (Level.ScenesCount > 0 ? (Actor)Level.GetScene(0) : null);
        }

        private static bool ContainsBoxBrush(Actor actor)
        {
            if (actor == null || !actor)
                return false;
            if (actor is BoxBrush)
                return true;

            Actor[] children = actor.Children;
            if (children == null)
                return false;

            for (int i = 0; i < children.Length; i++)
            {
                if (ContainsBoxBrush(children[i]))
                    return true;
            }
            return false;
        }

        private void ApplyActorSpawned(ActorSpawnedPacket pkt)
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

            if (ContainsBoxBrush(root))
                root.Scene?.BuildCSG();

            MarkSceneAndInspector(root.Scene, root);
        }

        private void ApplyActorDeleted(ActorDeletedPacket pkt)
        {
            if (pkt.ActorIds == null)
                return;

            for (int i = 0; i < pkt.ActorIds.Length; i++)
            {
                Actor actor = Level.FindActor(pkt.ActorIds[i]);
                if (actor == null || actor is Scene)
                    continue;

                bool rebuildCsg = ContainsBoxBrush(actor);
                Scene scene = actor.Scene;
                _lastSyncedActorJson.Remove(actor.ID);
                Script[] scripts = actor.Scripts;
                if (scripts != null)
                {
                    for (int j = 0; j < scripts.Length; j++)
                    {
                        if (scripts[j] != null)
                            _lastSyncedScriptJson.Remove(scripts[j].ID);
                    }
                }

                FlaxEngine.Object.Destroy(ref actor);
                if (rebuildCsg)
                    scene?.BuildCSG();
                MarkSceneAndInspector(scene, actor);
            }

            Scripting.FlushRemovedObjects();
        }

        private void ApplyActorTransform(ActorTransformPacket pkt)
        {
            if (pkt.ActorIds == null || pkt.LocalTransforms == null)
                return;

            bool anySelected = false;
            HashSet<Scene> csgScenes = null;
            int count = Math.Min(pkt.ActorIds.Length, pkt.LocalTransforms.Length);
            for (int i = 0; i < count; i++)
            {
                Actor actor = Level.FindActor(pkt.ActorIds[i]);
                if (actor == null)
                    continue;

                actor.LocalTransform = FlaxSerializationBridge.ToFlaxTransform(pkt.LocalTransforms[i]);
                if (pkt.IsFinal)
                {
                    if (actor.Scene != null)
                    {
                        Editor.Instance.Scene.MarkSceneEdited(actor.Scene);
                        if (ContainsBoxBrush(actor))
                        {
                            csgScenes ??= new HashSet<Scene>();
                            csgScenes.Add(actor.Scene);
                        }
                    }

                    if (!(actor is Terrain) && !(actor is Foliage) && _lastSyncedActorJson.ContainsKey(actor.ID))
                        _lastSyncedActorJson[actor.ID] = actor.ToJson();

                    if (IsActorSelectedInInspector(actor))
                        anySelected = true;
                }
            }

            if (csgScenes != null)
            {
                foreach (Scene s in csgScenes)
                    s?.BuildCSG();
            }

            if (pkt.IsFinal && anySelected)
                (_hookedPresenter ?? Editor.Instance.Windows?.PropertiesWin?.Presenter)?.BuildLayoutOnUpdate();
        }

        private void ApplyActorParentChanged(ActorParentChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            Actor newParent = ResolveParentActor(pkt.NewParentId);
            if (newParent != null)
                actor.SetParent(newParent, false, false);
            actor.OrderInParent = pkt.NewOrderInParent;
            actor.LocalTransform = FlaxSerializationBridge.ToFlaxTransform(pkt.LocalTransform);
            if (ContainsBoxBrush(actor))
                actor.Scene?.BuildCSG();
            MarkSceneAndInspector(actor.Scene, actor);
        }

        private void ApplyActorOrderChanged(ActorOrderChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            actor.OrderInParent = pkt.OrderInParent;
            if (ContainsBoxBrush(actor))
                actor.Scene?.BuildCSG();
            MarkSceneAndInspector(actor.Scene, actor);
        }

        private void ApplyActorNameChanged(ActorNameChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId) ?? (Actor)Level.FindScene(pkt.ActorId);
            if (actor == null)
                return;

            actor.Name = pkt.Name ?? string.Empty;
            if (!(actor is Terrain) && !(actor is Foliage) && _lastSyncedActorJson.ContainsKey(actor.ID))
                _lastSyncedActorJson[actor.ID] = actor.ToJson();
            UpdateActorTreeNodeVisuals(actor);
            MarkSceneAndInspector(actor is Scene s ? s : actor.Scene, actor);
        }

        private void ApplyActorActiveChanged(ActorActiveChangedPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId);
            if (actor == null || actor is Scene)
                return;

            actor.IsActive = pkt.IsActive;
            if (ContainsBoxBrush(actor))
                actor.Scene?.BuildCSG();
            if (!(actor is Terrain) && !(actor is Foliage) && _lastSyncedActorJson.ContainsKey(actor.ID))
                _lastSyncedActorJson[actor.ID] = actor.ToJson();
            UpdateActorTreeNodeVisuals(actor);
            MarkSceneAndInspector(actor.Scene, actor);
        }

        private void ApplyActorProperties(ActorPropertiesPacket pkt)
        {
            Actor actor = Level.FindActor(pkt.ActorId) ?? (Actor)Level.FindScene(pkt.ActorId);
            if (actor == null)
                return;

            if (pkt.IsPartialPatch)
            {
                if (!string.IsNullOrEmpty(pkt.ActorJson))
                    actor.FromJson(pkt.ActorJson);
            }
            else
            {
                if (!string.IsNullOrEmpty(pkt.ActorJson))
                    actor.FromJson(pkt.ActorJson);

                if (actor is Scene)
                {
                    if (!string.IsNullOrEmpty(pkt.Name))
                        actor.Name = pkt.Name;
                }
                else
                {
                    actor.Name = pkt.Name ?? actor.Name;
                    actor.IsActive = pkt.IsActive;
                    actor.LocalTransform = FlaxSerializationBridge.ToFlaxTransform(pkt.LocalTransform);
                }
            }

            PostApplyActorProperties(actor, pkt.ActorJson, pkt.IsPartialPatch);
            MarkSceneAndInspector(actor is Scene sceneActor ? sceneActor : actor.Scene, actor);
        }

        private void PostApplyActorProperties(Actor actor, string json, bool isPartialPatch)
        {
            if (actor == null || !actor)
                return;

            if (!isPartialPatch || (json != null && (json.Contains("\"Name\"") || json.Contains("\"IsActive\""))))
                UpdateActorTreeNodeVisuals(actor);

            if (actor is BoxBrush)
                actor.Scene?.BuildCSG();
            else if (actor is Foliage foliage)
                foliage.RebuildClusters();
            else if (actor is Spline spline)
                _onSplineEditedMethod?.Invoke(null, new object[] { spline });
            else if (actor is StaticModel staticModel && !isPartialPatch && !HasJsonKey(json, "VertexColors"))
                staticModel.RemoveVertexColors();
            else if (actor is Cloth cloth && !isPartialPatch && !HasJsonKey(json, "Paint"))
                cloth.SetPaint(null);

            if (!(actor is Terrain) && !(actor is Foliage))
            {
                _lastSyncedActorJson[actor.ID] = actor.ToJson();
                TrimJsonCachesIfNeeded();
            }
        }

        private static bool HasJsonKey(string json, string key)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(key))
                return false;

            try
            {
                return JObject.Parse(json).ContainsKey(key);
            }
            catch
            {
                return false;
            }
        }

        private static void UpdateActorTreeNodeVisuals(Actor actor)
        {
            if (actor == null || !actor)
                return;

            ActorNode node = Editor.Instance?.Scene?.GetActorNode(actor);
            var treeNode = node?.TreeNode;
            if (treeNode == null)
                return;

            treeNode.UpdateText();
            _cacheTextColorMethod?.Invoke(treeNode, null);
        }

        private void ApplyScriptAdded(ScriptAddedPacket pkt)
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

            _lastSyncedScriptJson[script.ID] = JsonSerializer.Serialize(script);
            TrimJsonCachesIfNeeded();
            MarkSceneAndInspector(actor.Scene, actor);
        }

        private void ApplyScriptRemoved(ScriptRemovedPacket pkt)
        {
            Guid scriptId = pkt.ScriptId;
            _lastSyncedScriptJson.Remove(scriptId);
            Script script = FlaxEngine.Object.TryFind<Script>(ref scriptId);
            if (script == null)
                return;

            Actor owner = script.Actor;
            Scene scene = owner?.Scene;
            FlaxEngine.Object.Destroy(ref script);
            Scripting.FlushRemovedObjects();
            MarkSceneAndInspector(scene, owner);
        }

        private void ApplyScriptProperties(ScriptPropertiesPacket pkt)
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

            _lastSyncedScriptJson[script.ID] = JsonSerializer.Serialize(script);
            TrimJsonCachesIfNeeded();
            MarkSceneAndInspector(script.Actor?.Scene, script.Actor);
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

        private void ApplyActorPrefabLink(ActorPrefabLinkPacket pkt)
        {
            if (pkt.ActorIds == null)
                return;

            for (int i = 0; i < pkt.ActorIds.Length; i++)
            {
                Guid id = pkt.ActorIds[i];
                SceneObject obj = Level.FindActor(id) ?? (SceneObject)FlaxEngine.Object.TryFind<Script>(ref id);
                if (obj == null)
                    continue;

                if (pkt.IsLinked && pkt.PrefabIds != null && i < pkt.PrefabIds.Length && pkt.PrefabIds[i] != Guid.Empty)
                {
                    Guid prefabObjId = pkt.PrefabObjectIds != null && i < pkt.PrefabObjectIds.Length
                        ? pkt.PrefabObjectIds[i]
                        : Guid.Empty;
                    obj.LinkPrefab(pkt.PrefabIds[i], prefabObjId);
                }
                else
                {
                    obj.BreakPrefabLink();
                }

                if (obj is Actor actor)
                {
                    UpdateActorTreeNodeVisuals(actor);
                    MarkSceneAndInspector(actor.Scene, actor);
                }
                else if (obj is Script script)
                {
                    MarkSceneAndInspector(script.Actor?.Scene, script.Actor);
                }
            }
        }

        private void ApplyTerrainPatch(TerrainPatchPacket pkt)
        {
            if (pkt.TerrainId == Guid.Empty)
                return;

            Terrain terrain = Level.FindActor(pkt.TerrainId) as Terrain;
            if (terrain == null || !terrain)
                return;

            var patchCoord = new Int2(pkt.PatchX, pkt.PatchZ);
            switch (pkt.Action)
            {
                case TerrainPatchAction.AddOrUpdatePatch:
                    if (!terrain.HasPatch(ref patchCoord))
                        terrain.AddPatch(ref patchCoord);
                    if (!string.IsNullOrEmpty(pkt.PatchData))
                        TerrainTools.DeserializePatch(terrain, ref patchCoord, pkt.PatchData);
                    else
                        TerrainTools.InitializePatch(terrain, ref patchCoord);
                    break;

                case TerrainPatchAction.DeletePatch:
                    if (terrain.HasPatch(ref patchCoord))
                        terrain.RemovePatch(ref patchCoord);
                    break;

                case TerrainPatchAction.SetChunkMaterial:
                    var chunkCoord = new Int2(pkt.ChunkX, pkt.ChunkZ);
                    MaterialBase mat = pkt.MaterialId != Guid.Empty
                        ? Content.LoadAsync<MaterialBase>(pkt.MaterialId)
                        : null;
                    terrain.SetChunkOverrideMaterial(ref patchCoord, ref chunkCoord, mat);
                    break;
            }

            MarkSceneAndInspector(terrain.Scene, terrain);
        }

        private bool IsActorSelectedInInspector(Actor target)
        {
            if (target == null)
                return false;

            var selection = (_hookedPresenter ?? Editor.Instance.Windows?.PropertiesWin?.Presenter)?.Selection;
            if (selection == null || selection.Count == 0)
                return false;

            for (int i = 0; i < selection.Count; i++)
            {
                if (TryResolveSceneObject(selection[i], out Actor selectedActor, out Script selectedScript))
                {
                    if (selectedActor == target || selectedScript?.Actor == target)
                        return true;
                }
            }
            return false;
        }

        private void MarkSceneAndInspector(Scene scene, Actor editedActor = null)
        {
            if (scene != null)
                Editor.Instance.Scene.MarkSceneEdited(scene);

            var presenter = _hookedPresenter ?? Editor.Instance.Windows?.PropertiesWin?.Presenter;
            if (presenter == null)
                return;

            if (editedActor != null && !IsActorSelectedInInspector(editedActor))
                return;

            presenter.BuildLayoutOnUpdate();
        }

        #endregion
    }
}
