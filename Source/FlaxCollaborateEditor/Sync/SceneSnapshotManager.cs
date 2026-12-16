using System;
using System.Collections.Generic;
using FlaxCollaborate.Protocol;
using FlaxEditor;
using FlaxEngine;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Captures and restores full loaded scene snapshots for initial sync and resyncs.
    /// </summary>
    public static class SceneSnapshotManager
    {
        /// <summary>
        /// Captures all currently loaded scenes into protocol DTOs.
        /// </summary>
        public static List<SceneEntryDto> CaptureLoadedScenes()
        {
            int count = Level.ScenesCount;
            var result = new List<SceneEntryDto>(count);
            for (int i = 0; i < count; i++)
            {
                Scene scene = Level.GetScene(i);
                if (scene == null)
                    continue;

                byte[] bytes = Level.SaveSceneToBytes(scene, false);
                if (bytes == null || bytes.Length == 0)
                    continue;

                result.Add(new SceneEntryDto
                {
                    SceneId = scene.ID,
                    Name = scene.Name ?? string.Empty,
                    Path = scene.Path ?? string.Empty,
                    SceneBytes = bytes
                });
            }

            return result;
        }

        /// <summary>
        /// Replaces all currently loaded scenes with the provided snapshot.
        /// </summary>
        /// <returns><c>true</c> if the snapshot was applied; <c>false</c> if cancelled by the user or invalid.</returns>
        public static bool ApplySceneSnapshot(
            List<SceneEntryDto> scenes,
            bool promptIfUnsaved,
            Action<bool> setApplyingRemote)
        {
            if (scenes == null)
                return false;

            if (promptIfUnsaved && Editor.Instance.Scene.IsEdited())
            {
                DialogResult answer = MessageBox.Show(
                    "You have unsaved scene changes. Replace your local scenes with the host's snapshot?",
                    "Flax Collaborate",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (answer != DialogResult.Yes)
                    return false;
            }

            setApplyingRemote?.Invoke(true);
            try
            {
                Editor.Instance.Scene.ClearRefsToSceneObjects(true);
                Level.UnloadAllScenes();
                Scripting.FlushRemovedObjects();

                for (int i = 0; i < scenes.Count; i++)
                {
                    SceneEntryDto entry = scenes[i];
                    if (entry?.SceneBytes == null || entry.SceneBytes.Length == 0)
                        continue;

                    Level.LoadSceneFromBytes(entry.SceneBytes);
                }

                Editor.Instance.Windows.PropertiesWin?.Presenter?.BuildLayoutOnUpdate();
                return true;
            }
            finally
            {
                setApplyingRemote?.Invoke(false);
            }
        }
    }
}
