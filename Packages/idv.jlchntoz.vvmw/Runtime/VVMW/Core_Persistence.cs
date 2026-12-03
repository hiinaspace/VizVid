#if VRC_ENABLE_PLAYER_PERSISTENCE
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Persistence;
using JLChnToZ.VRC.Foundation.I18N;

namespace JLChnToZ.VRC.VVMW {
    public partial class Core {
        [SerializeField, LocalizedLabel] internal bool enablePersistence = true;
        [SerializeField] internal string volumePersistenceKey;
        [SerializeField] internal string mutedPersistenceKey;
        [SerializeField] internal string levelerPersistenceKey;

        /// <summary>
        /// Event called when player persistence data is loaded.
        /// Internal use only. Do not call this method.
        /// </summary>
        /// <param name="player"></param>
        public override void OnPlayerRestored(VRCPlayerApi player) {
            RestoreFromPersistence(player);
        }

        void RestoreFromPersistence(VRCPlayerApi player) {
            if (!player.isLocal || !enablePersistence) return;
            bool volumeUpdated = false;
            if (!string.IsNullOrEmpty(volumePersistenceKey) && PlayerData.TryGetFloat(player, volumePersistenceKey, out float volume)) {
                defaultVolume = volume;
                volumeUpdated = true;
            }
            if (!string.IsNullOrEmpty(mutedPersistenceKey) && PlayerData.TryGetBool(player, mutedPersistenceKey, out bool muted)) {
                defaultMuted = muted;
                volumeUpdated = true;
            }
            if (volumeUpdated) UpdateVolume();
            if (string.IsNullOrEmpty(levelerPersistenceKey)) return;
            if (PlayerData.TryGetInt(player, levelerPersistenceKey + "Mode", out int mode)) {
                levelerMode = Mathf.Clamp(mode, 0, 3);
                ApplyLevelerMode();
            }
            if (PlayerData.TryGetFloat(player, levelerPersistenceKey + "Responsiveness", out float resp))
                levelerResponsiveness = Mathf.Clamp01(resp);
            if (PlayerData.TryGetFloat(player, levelerPersistenceKey + "Target", out float target)) {
                lvHasLearned = target > LevelerFreeze;
                lvLearnedTarget = target;
            }
            if (PlayerData.TryGetBool(player, levelerPersistenceKey, out bool leveler))
                LevelerEnabled = leveler;
            SendEvent("_OnLevelerChange");
        }

        void SaveLevelerToPersistence() {
            if (!enablePersistence || string.IsNullOrEmpty(levelerPersistenceKey)) return;
            PlayerData.SetBool(levelerPersistenceKey, levelerEnabled);
            PlayerData.SetInt(levelerPersistenceKey + "Mode", levelerMode);
            PlayerData.SetFloat(levelerPersistenceKey + "Responsiveness", levelerResponsiveness);
            PlayerData.SetFloat(levelerPersistenceKey + "Target", lvHasLearned ? lvLearnedTarget : -99F);
        }

        void SaveVolumeToPersistence() {
            if (!enablePersistence) return;
            if (!string.IsNullOrEmpty(volumePersistenceKey))
                PlayerData.SetFloat(volumePersistenceKey, defaultVolume);
            if (!string.IsNullOrEmpty(mutedPersistenceKey))
                PlayerData.SetBool(mutedPersistenceKey, defaultMuted);
        }
    }
}
#else
using VRC.SDKBase;

namespace JLChnToZ.VRC.VVMW {
    public partial class Core {
        void RestoreFromPersistence(VRCPlayerApi player) {}

        void SaveVolumeToPersistence() {}

        void SaveLevelerToPersistence() {}
    }
}
#endif