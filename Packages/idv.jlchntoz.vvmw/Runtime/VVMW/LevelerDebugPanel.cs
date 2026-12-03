using UdonSharp;
using VRC.SDKBase;
using UnityEngine;
using UnityEngine.UI;
using JLChnToZ.VRC.Foundation;
using JLChnToZ.VRC.Foundation.I18N;

namespace JLChnToZ.VRC.VVMW {
    /// <summary>
    /// Read-only view of what auto volume is doing, for curious players and world builders:
    /// each stage's gain, the estimates, and this video's loudness distribution before and after,
    /// against the floor, target and ceiling. Not part of the default UIs; drop the
    /// "Auto Volume Debug" prefab next to a player.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.NoVariableSync)]
    [AddComponentMenu("VizVid/Components/Auto Volume Debug Panel")]
    public class LevelerDebugPanel : VizVidBehaviour {
        [LocalizedLabel(Key = "JLChnToZ.VRC.VVMW.Core")]
        [SerializeField, Locatable, BindUdonSharpEvent(nameof(_OnLevelerTick), nameof(_OnLevelerChange))] Core core;
        [SerializeField] Text text;
        [SerializeField] RectTransform[] sourceBars; // one per Core histogram bin, -45 LUFS first
        [SerializeField] RectTransform[] heardBars;
        [SerializeField] RectTransform floorMark, targetMark, ceilingMark; // positioned along the -45..0 LUFS axis
        [SerializeField] RectTransform levelerBar, ceilingBar, floorBar; // gain per stage, from the centre line, full width = 24 dB

        void OnEnable() {
            if (Utilities.IsValid(core)) _OnLevelerChange();
        }

        public void _OnLevelerChange() => _OnLevelerTick();

        public void _OnLevelerTick() {
            if (!gameObject.activeInHierarchy) return;
            float target = core.LevelerTarget;
            if (Utilities.IsValid(text)) {
                float est = core.LevelerLoudness, sh = core.LevelerShortLoudness;
                text.text = !core.LevelerEnabled ? "Auto volume off" :
                    "Mode " + ModeName(core.LevelerMode) + "   responsiveness " + core.LevelerResponsiveness.ToString("F2") + "\n" +
                    "gain " + Db(core.LevelerGainDb) + "  =  leveler " + Db(core.LevelerLevelStageDb) +
                    "  ceiling " + Db(core.LevelerCeilingStageDb) + "  floor " + Db(core.LevelerFloorStageDb) + "\n" +
                    "video estimate " + Lufs(est) + "   last 3 s " + Lufs(sh) + "\n" +
                    "target " + target.ToString("F1") + (core.LevelerTargetLearned ? " (from your slider)" : " (default)") +
                    "   boost room " + core.LevelerBoostRoom.ToString("F1") + " dB";
            }
            int n = core.LevelerHistogramBinCount, max = 1;
            for (int i = 0; i < n; i++) max = Mathf.Max(max, Mathf.Max(core.GetLevelerHistogram(false, i), core.GetLevelerHistogram(true, i)));
            DrawBars(sourceBars, false, max);
            DrawBars(heardBars, true, max);
            Mark(targetMark, target, true);
            Mark(ceilingMark, target + core.LevelerCeilingAbove, core.LevelerEnabled);
            float below = core.LevelerFloorBelow;
            Mark(floorMark, target - below, core.LevelerEnabled && below > 0);
            Stage(levelerBar, core.LevelerLevelStageDb);
            Stage(ceilingBar, core.LevelerCeilingStageDb);
            Stage(floorBar, core.LevelerFloorStageDb);
        }

        static string ModeName(int m) => m == 0 ? "Music" : m == 2 ? "Speech" : m == 3 ? "Night" : "Movie";

        static string Db(float db) => (db > 0.05F ? "+" : "") + db.ToString("F1");

        static string Lufs(float l) => l > -90 ? l.ToString("F1") : "--";

        void DrawBars(RectTransform[] bars, bool heard, int max) {
            if (!Utilities.IsValid(bars)) return;
            for (int i = 0; i < bars.Length; i++) {
                var b = bars[i];
                if (!Utilities.IsValid(b)) continue;
                b.localScale = new Vector3(1, Mathf.Max(0.01F, (float)core.GetLevelerHistogram(heard, i) / max), 1);
            }
        }

        static void Mark(RectTransform m, float lufs, bool show) {
            if (!Utilities.IsValid(m)) return;
            if (m.gameObject.activeSelf != show) m.gameObject.SetActive(show);
            float x = Mathf.Clamp01((lufs + 45) / 45);
            m.anchorMin = new Vector2(x, m.anchorMin.y);
            m.anchorMax = new Vector2(x, m.anchorMax.y);
        }

        // A bar from the centre: left for a cut, right for a boost; the panel's half width is 12 dB.
        static void Stage(RectTransform bar, float db) {
            if (!Utilities.IsValid(bar)) return;
            float f = Mathf.Clamp(db / 24F, -0.5F, 0.5F);
            bar.anchorMin = new Vector2(0.5F + Mathf.Min(0, f), bar.anchorMin.y);
            bar.anchorMax = new Vector2(0.5F + Mathf.Max(0, f), bar.anchorMax.y);
        }
    }
}
