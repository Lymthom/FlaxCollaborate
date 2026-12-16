using System;
using System.Collections.Generic;
using FlaxEngine;

namespace FlaxCollaborate.Sync
{
    /// <summary>
    /// Scans loaded scenes for asset references that are missing from the local content database.
    /// </summary>
    public static class MissingAssetScanner
    {
        /// <summary>
        /// Returns a sorted list of unique non-empty asset <see cref="Guid"/>s referenced by loaded scenes
        /// for which <see cref="FlaxEngine.Content.GetAssetInfo(Guid, out AssetInfo)"/> returns <c>false</c>.
        /// </summary>
        public static List<Guid> FindMissingAssetReferences()
        {
            var uniqueIds = new HashSet<Guid>();
            int scenesCount = Level.ScenesCount;
            for (int i = 0; i < scenesCount; i++)
            {
                Scene scene = Level.GetScene(i);
                if (scene == null || !scene)
                    continue;

                Guid[] refs = scene.GetAssetReferences();
                if (refs == null)
                    continue;

                for (int j = 0; j < refs.Length; j++)
                {
                    Guid id = refs[j];
                    if (id != Guid.Empty)
                        uniqueIds.Add(id);
                }
            }

            var missing = new List<Guid>();
            foreach (Guid id in uniqueIds)
            {
                if (!FlaxEngine.Content.GetAssetInfo(id, out _))
                    missing.Add(id);
            }

            missing.Sort();
            return missing;
        }
    }
}
