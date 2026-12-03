using System;
using UnityEngine;
using VRC.SDKBase;
using UdonSharp;
using JLChnToZ.VRC.Foundation.I18N;

namespace JLChnToZ.VRC.VVMW {
    public partial class Core {
        [SerializeField, LocalizedLabel] internal AudioSource[] audioSources;
        [SerializeField] internal AbstractAudioController[] audioControllers;
        [SerializeField, LocalizedLabel, Range(0, 1), FieldChangeCallback(nameof(Volume))]
        float defaultVolume = 1;
        [SerializeField, LocalizedLabel, FieldChangeCallback(nameof(Muted))]
        bool defaultMuted = false;
        [SerializeField, LocalizedLabel, Min(0)] float volumeFadeDuration = 0.5f;
        [SerializeField, LocalizedLabel] internal bool muteOnOutOfRange;
        [SerializeField, LocalizedLabel, Range(0, 1)] internal float outOfRangeVolume = 0f;
        AudioSource assignedAudioSource, assignedAudioSourceR;
        float currentFadeVolume = 0, targetFadeVolume = 0;
        bool isVolumeFading = false;
        float entryGain = 1;

        /// <summary>
        /// The volume of the audio.
        /// </summary>
        public float Volume {
            get => defaultMuted ? 0 : defaultVolume;
            set {
                defaultVolume = Mathf.Clamp01(value);
                if (value > 0) defaultMuted = false;
                LevelerTouch(); // the slider is the player's level: auto volume restarts from it
                UpdateVolume();
                SaveVolumeToPersistence();
            }
        }

        /// <summary>
        /// Whether the audio is muted.
        /// </summary>
        public bool Muted {
            get => defaultMuted;
            set {
                defaultMuted = value;
                UpdateVolume();
                SaveVolumeToPersistence();
            }
        }

        /// <summary>
        /// Linear gain of the current playlist entry (e.g. a loudness normalization),
        /// applied after the volume slider and fade curve. Attenuation only, clamped to [0, 1].
        /// </summary>
        /// <remarks>
        /// Reset to 1 when a new URL is played locally; <see cref="FrontendHandler"/> sets it
        /// for playlist entries on every client.
        /// </remarks>
        public float EntryGain {
            get => entryGain;
            set {
                entryGain = Mathf.Clamp01(value);
                ApplyVolume();
            }
        }

        void UpdateVolume() {
            if (!isVolumeFading) {
                isVolumeFading = true;
                _HandleVolumeFade();
            }
            SendEvent("_OnVolumeChange");
            UpdateAudioLinkVolume();
        }

#if COMPILER_UDONSHARP
        public
#endif
        void _HandleVolumeFade() {
            targetFadeVolume = defaultMuted ? 0 : hasRegion && !isCurrentCoreActive ? outOfRangeVolume : 1F;
            if (volumeFadeDuration <= 0 || Mathf.Approximately(currentFadeVolume, targetFadeVolume)) {
                currentFadeVolume = targetFadeVolume;
                isVolumeFading = false;
            } else {
                currentFadeVolume = Mathf.MoveTowards(currentFadeVolume, targetFadeVolume, UnityEngine.Time.deltaTime / volumeFadeDuration);
                SendCustomEventDelayedFrames(nameof(_HandleVolumeFade), 0);
            }
            ApplyVolume();
        }

        void ApplyVolume() {
            var volume = currentFadeVolume * defaultVolume;
            volume *= volume; // Volume is not linear
            volume *= entryGain; // Per-entry gain is linear and applied after the square
            volume = Mathf.Min(1, volume * levelerGain); // Auto volume (1 when off); boost is capped at full volume
            if (Utilities.IsValid(audioSources))
                for (int i = 0, ic = audioSources.Length; i < ic; i++) {
                    var audioSource = audioSources[i];
                    if (!Utilities.IsValid(audioSource)) continue;
                    audioSource.volume = volume;
                }
            if (Utilities.IsValid(audioControllers))
                for (int i = 0, ic = audioControllers.Length; i < ic; i++) {
                    var controller = audioControllers[i];
                    if (!Utilities.IsValid(controller)) continue;
                    controller.InternalSetVolume(volume);
                }
        }

        void SetAudioPitch() {
            if (!Utilities.IsValid(activeHandler)) return;
            var speed = activeHandler.Speed;
            if (Utilities.IsValid(audioSources))
                for (int i = 0, ic = audioSources.Length; i < ic; i++) {
                    var audioSource = audioSources[i];
                    if (!Utilities.IsValid(audioSource)) continue;
                    audioSource.pitch = speed;
                }
            if (Utilities.IsValid(audioControllers))
                for (int i = 0, ic = audioControllers.Length; i < ic; i++) {
                    var controller = audioControllers[i];
                    if (!Utilities.IsValid(controller)) continue;
                    controller.InternalSetPitch(speed);
                }
        }

#if !COMPILER_UDONSHARP
        void DrawAudioGizmos() {
            foreach (var audioSource in audioSources) {
                if (audioSource == null) continue;
                Gizmos.DrawIcon(audioSource.transform.position, "AudioSource Gizmo", true, Color.green);
            }
        }
#endif
    }
}
