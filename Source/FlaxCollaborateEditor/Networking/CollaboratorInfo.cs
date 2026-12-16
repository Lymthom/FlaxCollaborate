using System;
using System.Collections.Generic;
using FlaxCollaborate.Protocol;

namespace FlaxCollaborate.Networking
{
    /// <summary>
    /// Represents a connected participant in the collaborative editing session.
    /// </summary>
    public class CollaboratorInfo
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public NetColor Color { get; set; }
        public bool IsHost { get; set; }
        public UserActivityStatus Status { get; set; }
        public NetVec3 TargetPosition { get; set; }
        public NetVec3 CurrentPosition { get; set; }
        public NetQuat TargetOrientation { get; set; } = new NetQuat(0f, 0f, 0f, 1f);
        public NetQuat CurrentOrientation { get; set; } = new NetQuat(0f, 0f, 0f, 1f);
        public List<Guid> Selection { get; set; } = new List<Guid>();
        public HashSet<string> EditingScripts { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public int LastPingMs { get; set; }

        public UserInfoDto ToDto()
        {
            Guid[] selectionCopy;
            string[] scriptsCopy;
            lock (Selection)
            {
                selectionCopy = Selection.ToArray();
            }
            lock (EditingScripts)
            {
                scriptsCopy = new string[EditingScripts.Count];
                EditingScripts.CopyTo(scriptsCopy);
            }

            return new UserInfoDto
            {
                Id = Id,
                Name = Name,
                Color = Color,
                IsHost = IsHost,
                Status = Status,
                Position = CurrentPosition,
                Orientation = CurrentOrientation,
                Selection = selectionCopy,
                EditingScripts = scriptsCopy
            };
        }

        public static CollaboratorInfo FromDto(UserInfoDto dto)
        {
            if (dto == null)
                throw new ArgumentNullException(nameof(dto));

            var info = new CollaboratorInfo
            {
                Id = dto.Id,
                Name = dto.Name ?? string.Empty,
                Color = dto.Color,
                IsHost = dto.IsHost,
                Status = dto.Status,
                TargetPosition = dto.Position,
                CurrentPosition = dto.Position,
                TargetOrientation = dto.Orientation,
                CurrentOrientation = dto.Orientation
            };

            if (dto.Selection != null)
                info.Selection.AddRange(dto.Selection);

            if (dto.EditingScripts != null)
            {
                foreach (string s in dto.EditingScripts)
                {
                    if (!string.IsNullOrEmpty(s))
                        info.EditingScripts.Add(s);
                }
            }

            return info;
        }
    }
}
