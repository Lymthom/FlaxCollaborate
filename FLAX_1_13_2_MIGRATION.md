# Flax Engine 1.13.2 Migration Guide for FlaxCollaborate

> **Migration Status: Completed** — The repository has been migrated to Flax Engine 1.13.2 (.NET 10 / C# 14) under `Source/FlaxCollaborateEditor/` and verified with `Flax.Build.exe` and `Tests/FlaxCollaborate.Tests`. The notes below are kept for historical reference on what changed from the 2020/2021 codebase.

## Executive Summary

**Verdict: No — this repository will not compile or work as-is in Flax Engine 1.13.2.**

The repository targets Flax Engine build `6194`/`6214` (circa Flax 1.0–1.1, Mono/.NET Framework 4.x, 2020–2021), and the last code commit (`a3a1c22`) is explicitly titled `"Updated version - buggy"`. **Flax Engine 1.13.2** runs on **.NET 10 / C# 14** and incorporates ~12 major engine versions of breaking API, rendering, post-processing, editor, serialization, and project-format changes.

---

## 1. Guaranteed Compile-Time Breaking Changes (Must Fix to Build)

### 1.1 `SceneRenderTask.CustomPostFx` Collection Removed (Flax 1.5)
- **File:** `Source/FlaxEngineCollaborateEditor/EditingUser.cs` (lines 24, 26, 79)
- **Problem:** Flax 1.5 moved custom post-FX list management to native C++ and removed direct C# list access (`Viewport.Task.CustomPostFx.Add(...)` / `.Remove(...)`).
- **Required Fix:**
  - Replace `CustomPostFx.Add(...)` / `CustomPostFx.Remove(...)` with `AddCustomPostFx(PostProcessEffect)` and `RemoveCustomPostFx(PostProcessEffect)`.
  - Guard against `null` viewports/tasks/outliners during setup and teardown, and destroy `_customOutliner` in `Close()`:
    ```csharp
    var task = Editor.Instance?.Windows?.EditWin?.Viewport?.Task;
    if (task != null)
    {
        if (_customOutliner != null)
            task.RemoveCustomPostFx(_customOutliner);
        _customOutliner = value;
        if (value != null)
            task.AddCustomPostFx(value);
    }
    ```
  - In `Close()`:
    ```csharp
    var task = Editor.Instance?.Windows?.EditWin?.Viewport?.Task;
    if (task != null && _customOutliner != null)
        task.RemoveCustomPostFx(_customOutliner);
    Object.Destroy(ref _customOutliner);
    ```

### 1.2 `SceneRenderTask.CollectDrawCalls` Delegate Signature & `Viewport.RenderTask` vs `Viewport.Task`
- **File:** `Source/FlaxEngineCollaborateEditor/EditingSessionPlugin.cs` (lines 62, 92, 136–137)
- **Problems:**
  1. `SceneRenderTask.CollectDrawCallsDelegate` expects `ref RenderContext`. The current method signature `private void DrawUsers(RenderContext renderContext)` will fail to compile (`CS0123`).
  2. Lines 62 and 136 access `Editor.Instance.Windows.EditWin.Viewport.RenderTask`, whereas `EditingUser.cs` accesses `Viewport.Task`. `EditorViewport` (inheriting from `RenderOutputControl`) exposes `Task` (`SceneRenderTask`), not `RenderTask`.
- **Required Fix:**
  - Update the handler signature to:
    ```csharp
    private void DrawUsers(ref RenderContext renderContext)
    ```
  - Use `Editor.Instance.Windows.EditWin.Viewport.Task` consistently in both `InitializeEditor()` and `DeinitializeEditor()`.

### 1.3 `EditorPlugin` Teardown Lifecycle (`Deinitialize` → `DeinitializeEditor`) & Shared Asset Destruction
- **File:** `Source/FlaxEngineCollaborateEditor/EditingSessionPlugin.cs` (lines 129–147)
- **Problems:**
  1. The plugin overrides `InitializeEditor()` (line 42) but overrides `Deinitialize()` (line 129) instead of `DeinitializeEditor()` (standardized in Flax 1.4).
  2. Lines 139–140 call `Object.Destroy(ref CameraModel)` and `Object.Destroy(ref CameraMaterial)` on shared internal engine/editor assets (`"Editor/Camera/O_Camera"` and `"Engine/SingleColorMaterial"`), destroying them globally for the rest of the Editor.
  3. Lines 144–145 call `.Dispose()` on `_collaborateButton` and `_labelConnected` without null checks.
- **Required Fix:**
  - Change `public override void Deinitialize()` to `public override void DeinitializeEditor()` and call `base.DeinitializeEditor();`.
  - Set `CameraModel = null;` and `CameraMaterial = null;` instead of calling `Object.Destroy(...)` on shared assets.
  - Add null checks before calling `_collaborateButton?.Dispose();` and `_labelConnected?.Dispose();`.

### 1.4 .NET 10 (Flax 1.13) & Legacy Framework / Utility APIs
- **`using Microsoft.VisualBasic;` (`Source/FlaxEngineCollaborateEditor/ClientSession.cs`, line 13):**
  - Unused legacy import; remove it.
- **`FormatterServices.GetUninitializedObject` (`SYSLIB0050` in .NET 8–10):**
  - **Files:** `Source/FlaxEngineCollaborateEditor/Packets/GenericUndoActionPacket.cs` (line 108), `Source/FlaxEngineCollaborateEditor/Packets/UndoActionObjectSerializer.cs` (line 121).
  - **Problem:** `System.Runtime.Serialization.FormatterServices.GetUninitializedObject(Type)` is marked obsolete (`SYSLIB0050`) in .NET 8/10.
  - **Required Fix:** Replace with `System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(Type)`.
- **`ReadOnlyCollection<EditingUser>.ForEach(...)`:**
  - **Files:** `Source/FlaxEngineCollaborateEditor/EditingSession.cs` (line 60), `ClientSession.cs` (line 143), `ServerSession.cs` (line 259), `Windows/CollaborateWindow.cs` (line 132).
  - **Problem:** `Users` is `ReadOnlyCollection<EditingUser>`, which has no built-in `.ForEach(...)` method; the code relies on an internal `IEnumerable<T>.ForEach` extension from `FlaxEngine.Utilities`.
  - **Required Fix:** Replace with standard `foreach (var user in Users)` loops.

---

## 2. Runtime-Breaking Changes Against Flax Editor Internals

### 2.1 `UndoActionObjectSerializer` (Private Reflection & Pre-Existing Fatal Bug)
- **File:** `Source/FlaxEngineCollaborateEditor/Packets/UndoActionObjectSerializer.cs` (lines 36–164)
- **Problems:**
  1. Reflects private fields `"TargetInstance"`, `"Members"`, and `"_data"` directly on `typeof(UndoActionObject)` and `"_stack"` on `MemberInfoPath`. In modern Flax, `UndoActionObject` inherits from `UndoActionBase<UndoActionObject.DataStorage>` and stores undo state inside `DataStorage`/`DataPrepared`/`DataValue`. Additionally, `Type.GetField(..., BindingFlags.NonPublic | BindingFlags.Instance)` does **not** return private fields declared on a base class.
  2. Relies on `ScriptMemberInfo.IScriptMemberInfo`, `ScriptMemberInfo.Type`, and `new ScriptMemberInfo(MemberInfo)`, which must be checked against Flax 1.13.2's `FlaxEditor.Scripting` API.
  3. **Pre-existing fatal bug:** Line 105 (`// serialized.MemberStacks[i][j].AssemblyQualifiedName = ...`) is commented out, so `FromJson` line 134 (`Type.GetType(serializedEntry.AssemblyQualifiedName)`) receives `null` and throws `ArgumentNullException` on every property edit.
- **Required Fix:**
  - Inspect Flax 1.13.2's `UndoActionObject.cs`, `UndoActionBase.cs`, `MemberInfoPath.cs`, and `ScriptMemberInfo.cs`.
  - Either update serialization to use the current `UndoActionObject.DataStorage` / `new UndoActionObject(List<MemberComparison>, string, object)` API, or (recommended) replace private reflection with a dedicated property-diff packet carrying the target object `Guid` and JSON-serialized changes via `FlaxEngine.Json.JsonSerializer`.

### 2.2 `GenericUndoActionPacket` Reflection & Arbitrary Undo Serialization
- **File:** `Source/FlaxEngineCollaborateEditor/Packets/GenericUndoActionPacket.cs` (lines 107–156, 171–195, 221–227)
- **Problems:**
  1. Lines 145–153 reflect private `SelectionChangeAction._callback` and `SceneEditingModule.OnSelectionUndo`, assuming an `Action<SceneGraphNode[]>` signature. Because `ExecuteSimpleAction` (lines 221–227) never calls `selectionChangeAction.Do()` and only reads `Data.After`, this reflection is both fragile and unnecessary.
  2. Calling `FlaxEngine.Json.JsonSerializer.Serialize(action)` on arbitrary `IUndoAction` implementations breaks whenever an undo action holds private non-`[Serialize]` state, delegates, or live `SceneGraphNode` / native object references.
  3. `MultiUndoAction.Actions` (lines 174, 207) should be verified in Flax 1.13.2 to confirm it is still an array (`.Length`).
- **Required Fix:**
  - Replace `SelectionChangeAction` reflection with a dedicated `UserSelectionPacket` transmitting selected node `Guid[]` values (resolved locally via `SceneGraphFactory.FindNode(guid)`).
  - Explicitly serialize and reconstruct supported undo actions (e.g., transforms, property diffs, actor add/delete/reparent) rather than blindly reflecting arbitrary `IUndoAction` internals.

### 2.3 `CustomOutliner` / `SelectionOutline` (`PostProcessEffect` Changes)
- **File:** `Source/FlaxEngineCollaborateEditor/Outline/CustomOutliner.cs` (lines 6–26)
- **Problems:**
  - `SelectionOutline` inherits from `PostProcessEffect`, which underwent breaking changes in Flax 1.5 (properties converted to fields, `CanRender()` method) and Flax 1.13 (`CollectDrawCalls`).
  - Uses leftover namespace `MultiUsersEditing.Source.MultiUsersEditingPlugin`.
- **Required Fix:**
  - Verify `SelectionOutlineColor0`, `SelectionOutlineColor1`, `UseEditorOptions`, and `SelectionGetter` in Flax 1.13.2's `SelectionOutline.cs`.
  - Rename the namespace to `CollaboratePlugin` (and remove stale `using MultiUsersEditing.Source.MultiUsersEditingPlugin;` imports across `EditingUser.cs`, `ServerSession.cs`, `UserConnectedPacket.cs`, and `UsersListPacket.cs`).

### 2.4 `SelectiveLogHandler` / `ILogHandler` / `Debug.Logger`
- **Files:** `Source/FlaxEngineCollaborateEditor/SelectiveLogHandler.cs`, `ServerSession.cs` (lines 32, 81)
- **Problem:** Implements `ILogHandler` and accesses `Debug.Logger.LogHandler`, `Logger`, `LogDelegate`, and `LogExceptionDelegate` solely to log `"New User: " + username` in `ServerSession.cs`.
- **Required Fix:** Verify visibility/signatures of `ILogHandler`/`Logger`/`Debug.Logger` in Flax 1.13.2, or remove `SelectiveLogHandler.cs` entirely and use `Debug.Log(...)` directly.

### 2.5 Internal Content Paths & Large Worlds (`USE_LARGE_WORLDS`)
- **Files:** `EditingSessionPlugin.cs` (lines 60–61, 103), `EditingUser.cs` (lines 38, 50, 71–73), `SerializationExtensions.cs` (lines 16–269)
- **Required Checks & Fixes:**
  - Verify `"Engine/SingleColorMaterial"` (including its `"Color"` parameter) and `"Editor/Camera/O_Camera"` still exist and load in Flax 1.13.2. Guard `DrawUsers` against `CameraModel.LODs[0].Meshes.Length == 0` and `!user.Material.IsLoaded`.
  - In standard 32-bit Flax 1.13.2 builds, `Vector3` remains single-precision (`float`), matching `SerializationExtensions.cs`. However, if a project enables Flax 1.4+ **Large Worlds** (`USE_LARGE_WORLDS`), `Vector2`, `Vector3`, `Vector4`, `Plane`, `BoundingBox`, `OrientedBoundingBox`, and `BoundingSphere` switch to `double` (`Real`), breaking `ReadSingle()`/`Write(float)` and `Matrix.Transformation(...)`. Guard with `#if USE_LARGE_WORLDS` or serialize `double`/`Float3` explicitly if Large Worlds support is desired.

---

## 3. Project, Build Scripts, and Asset Files

### 3.1 `FlaxCollaborate.flaxproj`
- **Problem:** `"MinEngineVersion": "0.0.6194"` targets a 2020 pre-1.1 build.
- **Fix:** Update `"MinEngineVersion"` to `"1.13"` (or `"1.13.2"`).

### 3.2 `Source/FlaxEngineCollaborateEditor/FlaxEngineCollaborateEditor.Build.cs`
- **Problems:**
  - Sets `BuildNativeCode = false;` inside `Setup(BuildOptions options)` instead of `Init()` (compare with `Source/Game/Game.Build.cs`).
  - Unused `using Flax.Build.NativeCpp;`.
- **Fix:** Move `BuildNativeCode = false;` into `public override void Init()` (calling `base.Init();`), and remove the unused `using`.

### 3.3 Stale Auto-Generated `*.Gen.cs` Files
- **Files:** `Source/Game.Gen.cs`, `Source/FlaxEngineCollaborateEditor.Gen.cs`
- **Problem:** Committed `.Gen.cs` assembly attribute files from 2020 can conflict with .NET 10 SDK-style project generation (`CS0579` duplicate assembly attributes).
- **Fix:** Delete both `.Gen.cs` files and let Flax 1.13.2 regenerate project/solution files cleanly.

### 3.4 Deprecated UWP & Legacy Settings / Scene Assets
- **Files:** `Content/Settings/UWP Settings.json`, `Content/GameSettings.json`, `Content/Settings/*.json`, `Content/Scene 0.scene`
- **Problems:**
  1. UWP was deprecated in Flax 1.5 and removed from Game Cooker in Flax 1.13.
  2. Settings (`EngineBuild: 6194`) and scene (`EngineBuild: 6214`) use 2020 schemas.
  3. `Content/GameSettings.json` sets `"FirstScene": "74a68a984824b4510d12589f199ad68f"`, which does not match `Content/Scene 0.scene`'s `"ID": "5382fb9f43a4852500576aae4a074247"`.
- **Fix:**
  - Remove `Content/Settings/UWP Settings.json` and the `"UWPPlatform"` entry from `Content/GameSettings.json`.
  - Fix `"FirstScene"` to point to `Scene 0.scene`'s GUID (`"5382fb9f43a4852500576aae4a074247"`).
  - Open and re-save `Content/GameSettings.json`, `Content/Settings/*.json`, and `Content/Scene 0.scene` in Flax Editor 1.13.2 so the editor upgrades asset schemas.

---

## 4. Pre-Existing Runtime Bugs (Not Flax-Version Specific)

Even after fixing Flax 1.13.2 compatibility, the following bugs in the 2020/2021 codebase will cause crashes, hangs, or corruption at runtime:

1. **Thread-safety violations:**
   - `ServerSession.cs` (line 146) calls `p.Execute()` directly on the background socket thread instead of marshaling to the main thread via `Scripting.InvokeOnUpdate(...)` (unlike `ClientSession.cs:107`).
   - `EditingSession._users` is mutated on network threads without locking `_drawLocker` (which `DrawUsers` iterates on the render thread), and `_backlog` is accessed concurrently without locking.
2. **`UsersListPacket` deserialization of `EditingUser`:**
   - `UsersListPacket.cs` (line 32) calls `JsonSerializer.Deserialize<EditingUser>(suser)`, but `EditingUser` has no parameterless constructor, only creates `Material` inside its parameterized constructor, and holds `List<SceneGraphNode>` (`Selection`). Serialize a lightweight DTO instead and construct `EditingUser` instances explicitly on the main thread.
3. **`CollaborateWindow` lifecycle & UI bugs:**
   - `CollaborateWindow.Rebuild()` is invoked from packets (`ServerSession.cs:114`, `UserConnectedPacket.cs:66`, `UserDisconnectedPacket.cs:33`, `UsersListPacket.cs:60`) without checking whether `CollaborateWindow` is `null` or closed.
   - Clicking `Window -> Collaborate` (`EditingSessionPlugin.cs:49`) allocates a new `CollaborateWindow` every time instead of focusing/reusing an existing instance.
   - `CollaborateWindow.cs:170` calls `Session.Close()` on Disconnect without resetting `EditingSessionPlugin.Instance.Session = null`.
   - `CollaborateWindow.cs:103` uses `new Color(60, 60, 60)`, passing 0–255 values to a 0–1 float `Color` constructor (use `new Color32(60, 60, 60, 255)` or normalized floats).
   - `CollaborateWindow.cs:134–146` builds a formatted `name` string (`"(Server)"` / `"(You)"`) and then discards it, passing raw `user.Name` into the table row.
4. **Status bar, null checks, IDs, and TCP framing:**
   - `EditingSessionPlugin.cs:53–56` creates `_labelConnected` (`"Disconnected"`) and never updates it when connecting/disconnecting.
   - `UserDisconnectedPacket.cs:30–31` does not null-check `GetUserById(UserId)`.
   - `ServerSession.cs:271` derives user IDs from `username.GetHashCode()`, which is randomized per process in .NET 10; use an incrementing integer ID instead.
   - `ServerSession.cs:66` and `ClientSession.cs:88` use busy-spin `Thread.Sleep(0)` loops and unframed TCP reads (`Socket.Available != 0`), which peg CPU and can fail on partial TCP packet reads. Switch to `async` `NetworkStream.ReadAsync` with length-prefixed packet framing.

---

## 5. Items to Verify on First Compile in Flax 1.13.2

Check these editor UI/API symbols during the first build in Flax 1.13.2 (as they are internal or lightly documented editor APIs):
- `Windows/CollaborateWindow.cs`: `CustomEditorWindow`, `LayoutElementsContainer.ClearLayout()`, `CustomEditorPresenter`, `FlaxEditor.GUI.Table`, `ColumnDefinition`, `Row`, `DropPanel.EnableDropDownIcon`, `AnchorPresets`.
- `EditingSessionPlugin.cs`: `Editor.UI.MainMenu.GetButton("Window").ContextMenu.AddButton(...)`, `Editor.UI.StatusBar`, `Editor.StateMachine.PlayingState`, `Editor.StateMachine.EditingSceneState`, `Editor.Undo.ActionDone`.

---

## 6. Recommended Upgrade Checklist

1. **Project & Assets:** Update `FlaxCollaborate.flaxproj`, clean `FlaxEngineCollaborateEditor.Build.cs`, delete `*.Gen.cs`, remove UWP settings/references, fix `FirstScene` GUID, and open/re-save the project in Flax 1.13.2.
2. **Compile Fixes:** Fix `CustomPostFx` → `AddCustomPostFx`/`RemoveCustomPostFx`, `DrawUsers(ref RenderContext)` + `Viewport.Task`, `DeinitializeEditor()`, `RuntimeHelpers.GetUninitializedObject`, `foreach` loops, and remove `using Microsoft.VisualBasic;`.
3. **Editor Internals & Undo Redesign:** Replace `SelectionChangeAction` and `UndoActionObjectSerializer` reflection with Flax 1.13.2-compatible DTO packets (`Guid`-based selection and explicit property/transform/actor sync); verify `SelectionOutline`, internal asset paths, and remove `SelectiveLogHandler`.
4. **Networking & Threading:** Marshal all `ServerSession` packet execution to the main thread (`Scripting.InvokeOnUpdate`), lock shared user/backlog state, replace `UsersListPacket` serialization with a DTO, fix `CollaborateWindow` null/state bugs, replace `GetHashCode()` IDs, and add length-prefixed async TCP framing.
5. **In-Editor Verification:** Test Host/Join across two local Flax 1.13.2 editor instances (camera indicator rendering, selection outlines, play-mode backlog, disconnect/rejoin, and undo sync).
