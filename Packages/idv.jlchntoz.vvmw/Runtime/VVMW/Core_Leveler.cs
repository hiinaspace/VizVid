using UnityEngine;
using UdonSharp;
using VRC.SDKBase;
using JLChnToZ.VRC.Foundation.I18N;

namespace JLChnToZ.VRC.VVMW {
    public partial class Core {
        // Runtime loudness leveler (attenuation only, local to each client).
        //
        // Every 0.25 s it reads a K-weighted (BS.1770) energy from the primary audio source's
        // spectrum, divided by the volume VizVid applied, and keeps a gated running mean since
        // the video started: an estimate of the video's integrated loudness. After a 3 s warm-up,
        // when that estimate is more than levelerDeadBand over levelerTarget, the gain slews down
        // towards target - estimate at levelerRate dB/s. It never rises within a video, is capped
        // at levelerMaxCut, and resets when a different URL starts. It stacks with EntryGain.
        // Tuned offline on 89 playlist tracks (vizvid-loudness-world tools/leveler-sim).
        const int LevelerBins = 512; // GetSpectrumData array length; the FFT spans 2x this many samples
        const float LevelerPeriod = 0.25F;
        const float LevelerWarmup = 3F;
        const float LevelerFreeze = -50F; // readings quieter than this (LUFS) are ignored
        const float LevelerReleaseRate = 6F; // dB/s back to unity when switched off
        const int LevelerHistoryLength = 120; // 30 s of ticks, for the stats display

        [SerializeField, LocalizedLabel, FieldChangeCallback(nameof(LevelerEnabled))]
        bool levelerEnabled = false;
        [SerializeField, LocalizedLabel] float levelerTarget = -14F;
        [SerializeField, LocalizedLabel, Min(0)] float levelerDeadBand = 1F;
        [SerializeField, LocalizedLabel, Min(0.1F)] float levelerRate = 2F;
        [SerializeField, LocalizedLabel] float levelerMaxCut = -12F;
        // dB added to 10*log10(weighted spectrum power) to get LUFS; calibrated in the editor.
        [SerializeField, LocalizedLabel] float levelerCalibration = 2F; // fitted in the VRChat client on two clips (2.0, 2.1); the editor read 0.9
        [SerializeField, LocalizedLabel] bool levelerDebugLog = false; // one log line per second while playing

        float[] levelerSpectrum, levelerWeights;
        bool isLevelerTicking, isLevelerRamping;
        float levelerDb, levelerTargetDb, levelerGain = 1;
        double levelerAccum;
        int levelerAccumCount, levelerTicks;
        string levelerUrl;
        float[] levelerHistDb, levelerHistLufs;
        int levelerHistHead, levelerHistCount;
        string levelerStatus = "";

        /// <summary>
        /// Whether the local loudness leveler is on. Off by default; per client, not synced.
        /// </summary>
        public bool LevelerEnabled {
            get => levelerEnabled;
            set {
                if (levelerEnabled == value) return;
                levelerEnabled = value;
                ResetLevelerEstimate();
                if (value) StartLevelerTick();
                else SetLevelerTarget(0);
                SendEvent("_OnLevelerChange");
                SaveLevelerToPersistence();
            }
        }

        /// <summary>The leveler's current linear gain (1 when off or not attenuating).</summary>
        public float LevelerGain => levelerGain;

        /// <summary>The leveler's current attenuation in dB (0 or negative).</summary>
        public float LevelerGainDb => levelerDb;

        /// <summary>The leveler's running integrated loudness estimate in LUFS, or -99 before the first reading.</summary>
        public float LevelerLoudness => levelerAccumCount > 0 ? ToLufs((float)(levelerAccum / levelerAccumCount)) : -99F;

        /// <summary>The loudness the leveler aims for, in LUFS.</summary>
        public float LevelerTarget => levelerTarget;

        /// <summary>How many leveler samples (one per 0.25 s while playing) the history holds, up to 30 s.</summary>
        public int LevelerHistoryCount => levelerHistCount;

        /// <summary>The leveler's attenuation in dB, <paramref name="age"/> samples ago (0 = newest).</summary>
        public float GetLevelerHistoryDb(int age) =>
            age < 0 || age >= levelerHistCount ? 0 : levelerHistDb[(levelerHistHead - 1 - age + LevelerHistoryLength) % LevelerHistoryLength];

        /// <summary>The leveler's loudness estimate in LUFS, <paramref name="age"/> samples ago (-99 before the first reading).</summary>
        public float GetLevelerHistoryLoudness(int age) =>
            age < 0 || age >= levelerHistCount ? -99F : levelerHistLufs[(levelerHistHead - 1 - age + LevelerHistoryLength) % LevelerHistoryLength];

        void RecordLevelerSample() {
            if (!Utilities.IsValid(levelerHistDb)) {
                levelerHistDb = new float[LevelerHistoryLength];
                levelerHistLufs = new float[LevelerHistoryLength];
            }
            levelerHistDb[levelerHistHead] = levelerDb;
            levelerHistLufs[levelerHistHead] = LevelerLoudness;
            levelerHistHead = (levelerHistHead + 1) % LevelerHistoryLength;
            if (levelerHistCount < LevelerHistoryLength) levelerHistCount++;
            if (levelerDebugLog && levelerTicks % 4 == 0)
                Debug.Log("[VizVid Leveler] db=" + levelerDb.ToString("F2") + " target=" + levelerTargetDb.ToString("F2") +
                    " est=" + LevelerLoudness.ToString("F2") + " readings=" + levelerAccumCount + "/" + levelerTicks + " " + levelerStatus);
        }

        static float ToLufs(float power) => -0.691F + 10F * Mathf.Log10(Mathf.Max(power, 1e-12F));

        // On enable (first and later): restart the tick, and finish a ramp a disable interrupted.
        void InitLeveler() {
            if (levelerEnabled) StartLevelerTick();
            if (!Mathf.Approximately(levelerDb, levelerTargetDb)) {
                levelerTargetDb = levelerEnabled ? levelerTargetDb : 0;
                isLevelerRamping = true;
                _LevelerRamp();
            }
        }

        // Udon drops pending delayed events when the object is disabled, so the loop flags must not stay set.
        void OnLevelerDisable() {
            isLevelerTicking = false;
            isLevelerRamping = false;
        }

        void ResetLevelerEstimate() {
            levelerAccum = 0;
            levelerAccumCount = 0;
            levelerTicks = 0;
        }

        // Called on video start: a different URL starts from unity gain.
        void OnLevelerVideoStart() {
            var url = VRCUrl.IsNullOrEmpty(localUrl) ? "" : localUrl.Get();
            if (url == levelerUrl) return;
            levelerUrl = url;
            ResetLevelerEstimate();
            levelerHistCount = levelerHistHead = 0;
            levelerDb = levelerTargetDb = 0;
            levelerGain = 1;
            ApplyVolume();
        }

        void StartLevelerTick() {
            if (isLevelerTicking) return;
            isLevelerTicking = true;
            SendCustomEventDelayedSeconds(nameof(_LevelerTick), LevelerPeriod);
        }

#if COMPILER_UDONSHARP
        public
#endif
        void _LevelerTick() {
            if (!levelerEnabled) {
                isLevelerTicking = false;
                return;
            }
            SendCustomEventDelayedSeconds(nameof(_LevelerTick), LevelerPeriod);
            if (!IsActiveInternal || !Utilities.IsValid(activeHandler) || !activeHandler.IsPlaying) return;
            LevelerStep();
            RecordLevelerSample();
            SendEvent("_OnLevelerTick");
        }

        void LevelerStep() {
            float power = ReadLevelerPower();
            if (power < 0) return; // muted, silent output or no source: hold
            levelerTicks++;
            if (ToLufs(power) > LevelerFreeze) {
                levelerAccum += power;
                levelerAccumCount++;
            }
            if (levelerTicks * LevelerPeriod < LevelerWarmup || levelerAccumCount == 0) return;
            float level = ToLufs((float)(levelerAccum / levelerAccumCount));
            if (level <= levelerTarget + levelerDeadBand) return;
            float target = Mathf.Max(levelerMaxCut, Mathf.Min(0, levelerTarget - level));
            if (target < levelerTargetDb) SetLevelerTarget(target);
        }

        // K-weighted power of the current output in calibrated linear units (LUFS = ToLufs(power)),
        // with the applied source volume divided out. Negative when it cannot be read.
        float ReadLevelerPower() {
            var src = assignedAudioSource;
            if (!Utilities.IsValid(src)) { levelerStatus = "no audio source"; return -1; }
            float vol = src.volume;
            if (vol < 1e-3F) { levelerStatus = "source volume 0"; return -1; }
            levelerStatus = src.name + " vol=" + vol.ToString("F3");
            if (!Utilities.IsValid(levelerWeights)) BuildLevelerWeights();
            float sum = SpectrumPower(src);
            var srcR = assignedAudioSourceR;
            if (Utilities.IsValid(srcR) && srcR != src) sum += SpectrumPower(srcR);
            else sum *= 2; // one source: assume both channels alike
            return sum / (vol * vol) * Mathf.Pow(10, levelerCalibration / 10F);
        }

        float SpectrumPower(AudioSource src) {
            src.GetSpectrumData(levelerSpectrum, 0, FFTWindow.BlackmanHarris);
            var s = levelerSpectrum;
            var w = levelerWeights;
            float sum = 0;
            for (int i = 0; i < LevelerBins; i++) {
                float m = s[i];
                sum += m * m * w[i];
            }
            return sum;
        }

        // |H(f)|^2 of the BS.1770 K-weighting (high shelf, then RLB high-pass) at each bin centre.
        void BuildLevelerWeights() {
            levelerSpectrum = new float[LevelerBins];
            levelerWeights = new float[LevelerBins];
            float fs = AudioSettings.outputSampleRate;
            if (fs <= 0) fs = 48000;
            // Shelf
            float k = Mathf.Tan(Mathf.PI * 1681.974450955533F / fs);
            float q = 0.7071752369554196F;
            float vh = Mathf.Pow(10, 3.999843853973347F / 20F);
            float vb = Mathf.Pow(vh, 0.4996667741545416F);
            float a0 = 1 + k / q + k * k;
            float sb0 = (vh + vb * k / q + k * k) / a0, sb1 = 2 * (k * k - vh) / a0, sb2 = (vh - vb * k / q + k * k) / a0;
            float sa1 = 2 * (k * k - 1) / a0, sa2 = (1 - k / q + k * k) / a0;
            // High-pass
            k = Mathf.Tan(Mathf.PI * 38.13547087602444F / fs);
            q = 0.5003270373238773F;
            a0 = 1 + k / q + k * k;
            float ha1 = 2 * (k * k - 1) / a0, ha2 = (1 - k / q + k * k) / a0;
            for (int i = 0; i < LevelerBins; i++) {
                float wr = Mathf.PI * i / LevelerBins; // bin i is at i * (fs / 2) / LevelerBins
                levelerWeights[i] = BiquadPower(sb0, sb1, sb2, sa1, sa2, wr) * BiquadPower(1, -2, 1, ha1, ha2, wr);
            }
        }

        static float BiquadPower(float b0, float b1, float b2, float a1, float a2, float w) {
            float c1 = Mathf.Cos(w), s1 = Mathf.Sin(w), c2 = Mathf.Cos(2 * w), s2 = Mathf.Sin(2 * w);
            float nr = b0 + b1 * c1 + b2 * c2, ni = -(b1 * s1 + b2 * s2);
            float dr = 1 + a1 * c1 + a2 * c2, di = -(a1 * s1 + a2 * s2);
            return (nr * nr + ni * ni) / Mathf.Max(dr * dr + di * di, 1e-12F);
        }

        void SetLevelerTarget(float db) {
            levelerTargetDb = db;
            if (isLevelerRamping || Mathf.Approximately(levelerDb, db)) return;
            isLevelerRamping = true;
            _LevelerRamp();
        }

        // Per-frame slew towards the target so steps are never audible as zipper noise.
#if COMPILER_UDONSHARP
        public
#endif
        void _LevelerRamp() {
            float rate = levelerTargetDb < levelerDb ? levelerRate : LevelerReleaseRate;
            levelerDb = Mathf.MoveTowards(levelerDb, levelerTargetDb, rate * UnityEngine.Time.deltaTime);
            levelerGain = Mathf.Pow(10, levelerDb / 20F);
            ApplyVolume();
            if (Mathf.Approximately(levelerDb, levelerTargetDb)) {
                levelerDb = levelerTargetDb;
                isLevelerRamping = false;
                return;
            }
            SendCustomEventDelayedFrames(nameof(_LevelerRamp), 0);
        }
    }
}
