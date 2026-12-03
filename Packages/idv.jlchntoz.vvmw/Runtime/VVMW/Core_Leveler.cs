using UnityEngine;
using UdonSharp;
using VRC.SDKBase;
using JLChnToZ.VRC.Foundation.I18N;

namespace JLChnToZ.VRC.VVMW {
    public partial class Core {
        // Runtime auto volume (local to each client), three stages on one gain:
        //
        //  - Leveler (slow): a running mean of K-weighted (BS.1770) loudness, windowed by the
        //    responsiveness, moves the gain toward target - estimate. Turns down at the down rate;
        //    turns up (a mode-dependent share of the gap) only after staying under target for 3 s.
        //  - Ceiling (fast): when the last ~0.5 s after the leveler goes over target + ceiling,
        //    cuts the excess quickly and lets go after a hold.
        //  - Floor (slow, some modes): when a non-silent 3 s level sits under target - floor,
        //    boosts toward it.
        //
        // The volume slider is the player's level: the gain is relative to it, the slider's handle
        // shows the gain (LevelerVisibleVolume), and moving the slider resets the gain and makes the
        // 3 s level being heard the new target. Boost is capped at full volume (AudioSource.volume 1).
        //
        // Every 0.25 s it reads one 1024-sample spectrum snapshot from the primary audio source,
        // with the applied volume divided out; gains ramp every frame. Prototyped and tuned by ear in
        // vizvid-loudness-world tools/auto-volume-lab (whose Udon-rate mode emulates this timing).
        const int LevelerBins = 512; // GetSpectrumData array length; the FFT spans 2x this many samples
        const float LevelerPeriod = 0.25F;
        const float LevelerFreeze = -50F; // readings quieter than this (LUFS) are ignored
        const float LevelerReleaseRate = 6F; // dB/s back to unity when switched off
        const float LevelerDeadBand = 1F;
        const float LevelerMaxCut = -18F; // leveler stage
        const float LevelerMaxTotalCut = -30F; // all stages
        const float LevelerSilenceGate = 18F; // 3 s level this far under target: hold, don't boost
        const float LevelerUpHold = 3F;
        const float LevelerShortWindow = 3F;
        const float LevelerCeilingWindow = 0.5F;
        const float LevelerFloorRelease = 6F;
        const float LevelerWindowStable = 600F, LevelerWindowFast = 1F;
        const float LevelerDownStable = 2F, LevelerDownFast = 20F;
        const float LevelerWarmStable = 3F, LevelerWarmFast = 0.5F;
        const int LevelerHistoryLength = 120; // 30 s of ticks, for the stats display
        const int LevelerHistogramBins = 45; // 1 dB each, -45 to 0 LUFS
        /// <summary>Auto volume modes, see <see cref="LevelerMode"/>.</summary>
        public const int LevelerModeMusic = 0, LevelerModeMovie = 1, LevelerModeSpeech = 2, LevelerModeNight = 3;

        [SerializeField, LocalizedLabel, FieldChangeCallback(nameof(LevelerEnabled))]
        bool levelerEnabled = false;
        [SerializeField, LocalizedLabel] float levelerTarget = -14F; // default target until the player moves the slider
        [SerializeField, LocalizedLabel, Range(0, 3)] int levelerMode = LevelerModeMovie;
        [SerializeField, LocalizedLabel, Range(0, 1)] float levelerResponsiveness = 0;
        // dB added to 10*log10(weighted spectrum power) to get LUFS; calibrated in the editor.
        [SerializeField, LocalizedLabel] float levelerCalibration = 2F; // fitted in the VRChat client on two clips (2.0, 2.1); the editor read 0.9
        [SerializeField, LocalizedLabel] bool levelerDebugLog = false; // one log line per second while playing

        float[] levelerSpectrum, levelerWeights;
        bool isLevelerTicking, isLevelerRamping, levelerModeApplied;
        // mode parameters
        float lvBoostAmount, lvMaxBoost, lvUpFraction, lvCeilAbove, lvCeilAttack, lvCeilRelease, lvCeilHold;
        bool lvFloorOn;
        float lvFloorBelow, lvFloorRate, lvFloorHold;
        // estimators (linear calibrated power) and timers
        float lvMean, lvShort, lvFast, lvTime, lvUnder, lvCeilFree, lvFloorUnder, lvLearnedTarget;
        bool lvHasLearned;
        int lvMeanN, lvShortN, lvFastN, levelerTicks, levelerReadings;
        // stage gains in dB: current and target
        float lvLev, lvLevT, lvCeil, lvCeilT, lvFloor, lvFloorT;
        float levelerDb, levelerGain = 1;
        string levelerUrl;
        float[] levelerHistDb, levelerHistLufs;
        int levelerHistHead, levelerHistCount;
        int[] levelerHistoSource, levelerHistoHeard;
        string levelerStatus = "";

        /// <summary>
        /// Whether the local auto volume is on. Off by default; per client, not synced.
        /// </summary>
        public bool LevelerEnabled {
            get => levelerEnabled;
            set {
                if (levelerEnabled == value) return;
                levelerEnabled = value;
                ResetLevelerEstimate();
                if (value) StartLevelerTick();
                else SetLevelerStageTargets(0, 0, 0);
                SendEvent("_OnLevelerChange");
                SaveLevelerToPersistence();
            }
        }

        /// <summary>Auto volume mode: 0 Music, 1 Movie (default), 2 Speech, 3 Night.</summary>
        public int LevelerMode {
            get => levelerMode;
            set {
                value = Mathf.Clamp(value, 0, 3);
                if (levelerMode == value && levelerModeApplied) return;
                levelerMode = value;
                ApplyLevelerMode();
                SendEvent("_OnLevelerChange");
                SaveLevelerToPersistence();
            }
        }

        /// <summary>How fast auto volume reacts, 0 (Stable) to 1 (Reflexive).</summary>
        public float LevelerResponsiveness {
            get => levelerResponsiveness;
            set {
                levelerResponsiveness = Mathf.Clamp01(value);
                SendEvent("_OnLevelerChange");
                SaveLevelerToPersistence();
            }
        }

        /// <summary>The auto volume's current linear gain (1 when off or holding).</summary>
        public float LevelerGain => levelerGain;

        /// <summary>The auto volume's current gain in dB, relative to the volume slider (negative = turned down).</summary>
        public float LevelerGainDb => levelerDb;

        /// <summary>The slow leveler stage's gain in dB.</summary>
        public float LevelerLevelStageDb => lvLev;

        /// <summary>The fast ceiling stage's gain in dB (0 or negative).</summary>
        public float LevelerCeilingStageDb => lvCeil;

        /// <summary>The floor stage's gain in dB (0 or positive).</summary>
        public float LevelerFloorStageDb => lvFloor;

        /// <summary>The running loudness estimate of this video in LUFS, or -99 before the first reading.</summary>
        public float LevelerLoudness => lvMeanN > 0 ? ToLufs(lvMean) : -99F;

        /// <summary>The source's last-3-seconds loudness in LUFS, or -99.</summary>
        public float LevelerShortLoudness => lvShortN > 0 ? ToLufs(lvShort) : -99F;

        /// <summary>The loudness auto volume aims for, in LUFS: learned from the slider, else the default.</summary>
        public float LevelerTarget => lvHasLearned ? lvLearnedTarget : levelerTarget;

        /// <summary>Whether the target was learned from the volume slider.</summary>
        public bool LevelerTargetLearned => lvHasLearned;

        /// <summary>How far above the target the ceiling stage acts, in dB, for the current mode.</summary>
        public float LevelerCeilingAbove => lvCeilAbove;

        /// <summary>How far under the target the floor stage acts, in dB, or 0 when this mode has no floor.</summary>
        public float LevelerFloorBelow => lvFloorOn ? lvFloorBelow : 0;

        /// <summary>Where the volume slider's handle should sit: the slider value with the gain applied.</summary>
        public float LevelerVisibleVolume => Mathf.Clamp01(Volume * Mathf.Pow(10, (levelerEnabled ? levelerDb : 0) / 40F));

        /// <summary>The most auto volume may turn up now, in dB: the mode's limit, capped at full volume.</summary>
        public float LevelerBoostRoom {
            get {
                float v = defaultVolume * defaultVolume * entryGain;
                float cap = v > 1e-4F ? -20F * Mathf.Log10(v) : lvMaxBoost;
                return Mathf.Max(0, Mathf.Min(lvMaxBoost, cap));
            }
        }

        /// <summary>How many samples (one per 0.25 s while playing) the history holds, up to 30 s.</summary>
        public int LevelerHistoryCount => levelerHistCount;

        /// <summary>The auto volume gain in dB, <paramref name="age"/> samples ago (0 = newest).</summary>
        public float GetLevelerHistoryDb(int age) =>
            age < 0 || age >= levelerHistCount ? 0 : levelerHistDb[(levelerHistHead - 1 - age + LevelerHistoryLength) % LevelerHistoryLength];

        /// <summary>The loudness estimate in LUFS, <paramref name="age"/> samples ago (-99 before the first reading).</summary>
        public float GetLevelerHistoryLoudness(int age) =>
            age < 0 || age >= levelerHistCount ? -99F : levelerHistLufs[(levelerHistHead - 1 - age + LevelerHistoryLength) % LevelerHistoryLength];

        /// <summary>Number of histogram bins: 1 dB each, from -45 LUFS.</summary>
        public int LevelerHistogramBinCount => LevelerHistogramBins;

        /// <summary>Ticks this video spent with its 3 s loudness in bin <paramref name="bin"/> (-45 + bin LUFS), as encoded or as heard.</summary>
        public int GetLevelerHistogram(bool heard, int bin) {
            var h = heard ? levelerHistoHeard : levelerHistoSource;
            return Utilities.IsValid(h) && bin >= 0 && bin < LevelerHistogramBins ? h[bin] : 0;
        }

        void ApplyLevelerMode() {
            levelerModeApplied = true;
            // Matches MODES in tools/auto-volume-lab. All modes cut fully and have a ceiling.
            switch (levelerMode) {
                case LevelerModeMusic:
                    lvBoostAmount = 0; lvMaxBoost = 0; lvUpFraction = 0.25F;
                    lvCeilAbove = 8; lvCeilAttack = 20; lvCeilRelease = 1.5F; lvCeilHold = 3;
                    lvFloorOn = false; lvFloorBelow = 12; lvFloorRate = 1; lvFloorHold = 3;
                    break;
                case LevelerModeSpeech:
                    lvBoostAmount = 0.7F; lvMaxBoost = 12; lvUpFraction = 0.4F;
                    lvCeilAbove = 4; lvCeilAttack = 40; lvCeilRelease = 3; lvCeilHold = 1.5F;
                    lvFloorOn = true; lvFloorBelow = 6; lvFloorRate = 2; lvFloorHold = 1.5F;
                    break;
                case LevelerModeNight:
                    lvBoostAmount = 1; lvMaxBoost = 15; lvUpFraction = 0.4F;
                    lvCeilAbove = 3; lvCeilAttack = 60; lvCeilRelease = 2; lvCeilHold = 3;
                    lvFloorOn = true; lvFloorBelow = 5; lvFloorRate = 2; lvFloorHold = 1.5F;
                    break;
                default: // Movie
                    lvBoostAmount = 0.3F; lvMaxBoost = 9; lvUpFraction = 0.25F;
                    lvCeilAbove = 6; lvCeilAttack = 30; lvCeilRelease = 2; lvCeilHold = 2;
                    lvFloorOn = true; lvFloorBelow = 12; lvFloorRate = 1; lvFloorHold = 3;
                    break;
            }
        }

        static float GLerp(float a, float b, float t) => Mathf.Exp(Mathf.Lerp(Mathf.Log(a), Mathf.Log(b), t));
        float LevelerWindow => GLerp(LevelerWindowStable, LevelerWindowFast, levelerResponsiveness);
        float LevelerDownRate => GLerp(LevelerDownStable, LevelerDownFast, levelerResponsiveness);
        float LevelerWarmup => Mathf.Lerp(LevelerWarmStable, LevelerWarmFast, levelerResponsiveness);

        void RecordLevelerSample() {
            if (!Utilities.IsValid(levelerHistDb)) {
                levelerHistDb = new float[LevelerHistoryLength];
                levelerHistLufs = new float[LevelerHistoryLength];
            }
            levelerHistDb[levelerHistHead] = levelerDb;
            levelerHistLufs[levelerHistHead] = LevelerLoudness;
            levelerHistHead = (levelerHistHead + 1) % LevelerHistoryLength;
            if (levelerHistCount < LevelerHistoryLength) levelerHistCount++;
            if (lvShortN > 0) {
                if (!Utilities.IsValid(levelerHistoSource)) {
                    levelerHistoSource = new int[LevelerHistogramBins];
                    levelerHistoHeard = new int[LevelerHistogramBins];
                }
                float sh = ToLufs(lvShort);
                int b = Mathf.FloorToInt(sh + 45);
                if (b >= 0 && b < LevelerHistogramBins) levelerHistoSource[b]++;
                b = Mathf.FloorToInt(sh + levelerDb + 45);
                if (b >= 0 && b < LevelerHistogramBins) levelerHistoHeard[b]++;
            }
            if (levelerDebugLog && levelerTicks % 4 == 0)
                Debug.Log("[VizVid Leveler] db=" + levelerDb.ToString("F2") + " lev=" + lvLev.ToString("F2") + " ceil=" + lvCeil.ToString("F2") +
                    " floor=" + lvFloor.ToString("F2") + " target=" + LevelerTarget.ToString("F2") + " est=" + LevelerLoudness.ToString("F2") +
                    " short=" + LevelerShortLoudness.ToString("F2") + " mode=" + levelerMode + " resp=" + levelerResponsiveness.ToString("F2") +
                    " readings=" + levelerReadings + "/" + levelerTicks + " " + levelerStatus);
        }

        static float ToLufs(float power) => -0.691F + 10F * Mathf.Log10(Mathf.Max(power, 1e-12F));

        // On enable (first and later): restart the tick, and finish a ramp a disable interrupted.
        void InitLeveler() {
            if (!levelerModeApplied) ApplyLevelerMode();
            if (levelerEnabled) {
                StartLevelerTick();
                StartLevelerRamp();
            } else SetLevelerStageTargets(0, 0, 0);
        }

        // Udon drops pending delayed events when the object is disabled, so the loop flags must not stay set.
        void OnLevelerDisable() {
            isLevelerTicking = false;
            isLevelerRamping = false;
        }

        void ResetLevelerEstimate() {
            lvMean = lvShort = lvFast = 0;
            lvMeanN = lvShortN = lvFastN = 0;
            lvTime = lvUnder = lvCeilFree = lvFloorUnder = 0;
            levelerTicks = levelerReadings = 0;
        }

        // Called on video start: a different URL starts a fresh estimate. The gain carries over
        // until the new video's own estimate moves it.
        void OnLevelerVideoStart() {
            var url = VRCUrl.IsNullOrEmpty(localUrl) ? "" : localUrl.Get();
            if (url == levelerUrl) return;
            levelerUrl = url;
            ResetLevelerEstimate();
            levelerHistCount = levelerHistHead = 0;
            if (Utilities.IsValid(levelerHistoSource))
                for (int i = 0; i < LevelerHistogramBins; i++) levelerHistoSource[i] = levelerHistoHeard[i] = 0;
        }

        // The player moved the volume slider: their level is now right. The gain resets to the
        // slider, and the 3 s level being heard becomes the target.
        void LevelerTouch() {
            lvLev = lvLevT = lvCeil = lvCeilT = lvFloor = lvFloorT = 0;
            lvUnder = lvCeilFree = lvFloorUnder = 0;
            levelerDb = 0;
            levelerGain = 1;
            if (levelerEnabled && lvShortN > 0 && ToLufs(lvShort) > LevelerFreeze) {
                lvLearnedTarget = ToLufs(lvShort);
                lvHasLearned = true;
                SaveLevelerToPersistence();
            }
            SendEvent("_OnLevelerTick");
        }

        /// <summary>Forget the target learned from the volume slider and go back to the default.</summary>
        public void ResetLevelerTarget() {
            lvHasLearned = false;
            SaveLevelerToPersistence();
            SendEvent("_OnLevelerChange");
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
            float dt = LevelerPeriod;
            levelerTicks++;
            lvTime += dt;
            if (ToLufs(power) > LevelerFreeze) {
                levelerReadings++;
                lvMeanN++; lvMean += (power - lvMean) * Mathf.Min(1, Mathf.Max(1F / lvMeanN, dt / LevelerWindow));
                lvShortN++; lvShort += (power - lvShort) * Mathf.Min(1, Mathf.Max(1F / lvShortN, dt / LevelerShortWindow));
                lvFastN++; lvFast += (power - lvFast) * Mathf.Min(1, Mathf.Max(1F / lvFastN, dt / LevelerCeilingWindow));
            }
            if (lvMeanN == 0 || lvTime < LevelerWarmup) return;
            float target = LevelerTarget, est = ToLufs(lvMean), sh = ToLufs(lvShort), boostRoom = LevelerBoostRoom;
            bool shortOk = lvShortN > 0;

            // Leveler
            float levT = lvLevT;
            float gap = target - est;
            float want = Mathf.Clamp(gap < 0 ? gap : gap * lvBoostAmount, LevelerMaxCut, boostRoom);
            float heard = est + lvLev;
            bool quietEnough = heard < target - LevelerDeadBand && shortOk && sh > target - LevelerSilenceGate;
            lvUnder = quietEnough ? lvUnder + dt : 0;
            if (heard > target + LevelerDeadBand && want < levT) levT = want;
            else if (lvUnder >= LevelerUpHold && want > levT) levT = want;

            // Ceiling: only the excess of the last ~0.5 s over target + ceiling
            float ceilT = lvCeilT;
            if (lvFastN > 0) {
                float need = Mathf.Min(0, target + lvCeilAbove - (ToLufs(lvFast) + lvLev));
                if (need < ceilT - 0.01F) { ceilT = need; lvCeilFree = 0; }
                else { lvCeilFree += dt; if (lvCeilFree >= lvCeilHold) ceilT = need; }
            }

            // Floor: boost a non-silent passage sitting under target - floor
            float floorT = 0;
            if (lvFloorOn && shortOk) {
                floorT = lvFloorT;
                float floorL = target - lvFloorBelow, after = sh + lvLev + lvCeil;
                if (after < floorL && sh > target - LevelerSilenceGate) {
                    lvFloorUnder += dt;
                    if (lvFloorUnder >= lvFloorHold) floorT = Mathf.Min(boostRoom - lvLev, Mathf.Max(floorT, floorL - sh - lvLev));
                } else {
                    lvFloorUnder = 0;
                    if (after > floorL + LevelerDeadBand || sh <= target - LevelerSilenceGate)
                        floorT = Mathf.Max(0, Mathf.Min(floorT, floorL - sh - lvLev));
                }
            }
            SetLevelerStageTargets(levT, ceilT, floorT);
        }

        // K-weighted power of the current output in calibrated linear units (LUFS = ToLufs(power)),
        // as after the playlist entry gain, before the volume slider. Negative when it cannot be read.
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
            // Divide out the slider, fade and auto volume but keep the playlist entry's gain: auto volume
            // works on the video as normalized, so it doesn't cut again what the entry gain already cut.
            float g = vol / Mathf.Max(entryGain, 1e-4F);
            return sum / (g * g) * Mathf.Pow(10, levelerCalibration / 10F);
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

        void SetLevelerStageTargets(float lev, float ceil, float floor) {
            lvLevT = lev;
            lvCeilT = ceil;
            lvFloorT = floor;
            StartLevelerRamp();
        }

        bool LevelerSettled =>
            Mathf.Approximately(lvLev, lvLevT) && Mathf.Approximately(lvCeil, lvCeilT) && Mathf.Approximately(lvFloor, lvFloorT);

        void StartLevelerRamp() {
            if (isLevelerRamping || LevelerSettled) return;
            isLevelerRamping = true;
            _LevelerRamp();
        }

        static float LevelerMove(float v, float target, float down, float up, float dt) =>
            v > target ? Mathf.Max(target, v - down * dt) : Mathf.Min(target, v + up * dt);

        // Per-frame slew of each stage towards its target so steps are never audible as zipper noise.
#if COMPILER_UDONSHARP
        public
#endif
        void _LevelerRamp() {
            float dt = UnityEngine.Time.deltaTime;
            float down = LevelerDownRate;
            bool on = levelerEnabled;
            lvLev = LevelerMove(lvLev, lvLevT, on ? down : LevelerReleaseRate, on ? down * lvUpFraction : LevelerReleaseRate, dt);
            lvCeil = LevelerMove(lvCeil, lvCeilT, lvCeilAttack, on ? lvCeilRelease : LevelerReleaseRate, dt);
            lvFloor = LevelerMove(lvFloor, lvFloorT, on ? LevelerFloorRelease : LevelerReleaseRate, lvFloorRate, dt);
            levelerDb = Mathf.Clamp(lvLev + lvCeil + lvFloor, LevelerMaxTotalCut, LevelerBoostRoom);
            levelerGain = Mathf.Pow(10, levelerDb / 20F);
            ApplyVolume();
            SendEvent("_OnLevelerVolume");
            if (LevelerSettled) {
                isLevelerRamping = false;
                return;
            }
            SendCustomEventDelayedFrames(nameof(_LevelerRamp), 0);
        }
    }
}
