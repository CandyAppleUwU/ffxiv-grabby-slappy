using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Windowing;

namespace GrabbySlappy;

public sealed partial class Plugin {
    private sealed class SettingsWindow : Window {
        private readonly Plugin plugin;

        public SettingsWindow(Plugin plugin) : base("Slappy & Grabby###GrabbySlappy") {
            this.plugin = plugin;
            Size = new Vector2(400, 470);
            SizeCondition = ImGuiCond.FirstUseEver;
        }

        public override void Draw() {
            var config = plugin.config;
            var changed = false;
            if(!string.IsNullOrEmpty(plugin.hookProblem)) {
                ImGui.TextColored(new Vector4(1f, 0.4f, 0.4f, 1f), plugin.hookProblem);
                ImGui.Separator();
            }
            changed |= ImGui.Checkbox("On", ref config.Enabled);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("In GPose", ref config.InGpose);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("In Duty", ref config.InDuty);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Also in dungeons, trials, raids... Never during combat; cutscenes always work.");

            // the key to hold
            ImGui.TextUnformatted("Hold to grab / slap:");
            ImGui.SameLine();
            if(plugin.CapturingKey != 0) CaptureKey(config);
            KeyButton(1, config.Key, "Click, then press the key you want to hold.");
            ImGui.TextUnformatted("Hold for group grab:");
            ImGui.SameLine();
            KeyButton(2, config.GroupKey, "Same as above, but both cheeks or both breasts move together.\nBelly and thighs stay one at a time.");
            ImGui.TextDisabled("Hold it, then click a circle to slap, or hold the click to grab and pull.");
            changed |= ImGui.Checkbox("Show circles", ref config.ShowCircles);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Off: nothing is drawn, but you can still grab and slap the same spots.");

            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextDisabled("Parts");
            changed |= ImGui.Checkbox("Butt", ref config.Butt);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Breasts", ref config.Breasts);
            ImGui.SameLine();
            // vanilla and soft-bone versions are one or the other: turning one on turns the other off
            if(ImGui.Checkbox("Vanilla Belly", ref config.Belly)) { if(config.Belly) config.RueBelly = false; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The belly on the lower spine (j_sebo_a).");
            ImGui.SameLine();
            if(ImGui.Checkbox("Vanilla Thighs", ref config.Thighs)) { if(config.Thighs) config.ThighJiggleBones = false; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The thighs on the leg's thigh bones (j_asi_a).");
            changed |= ImGui.Checkbox("Penis", ref config.Penis);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Erect and flaccid together (only one shows at a time). Bends along its length.");
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Balls", ref config.Balls);
            if(ImGui.Checkbox("Rue belly", ref config.RueBelly)) { if(config.RueBelly) config.Belly = false; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Moves the belly's own soft bones (iv_fukubu_phys, left and right) instead of the lower spine.\nFor bodies weighted to them.");
            ImGui.SameLine();
            if(ImGui.Checkbox("Thigh jiggle bones", ref config.ThighJiggleBones)) { if(config.ThighJiggleBones) config.Thighs = false; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Moves the soft bones inside the thighs (front and back) instead of the leg's thigh bone.\nFor bodies weighted to them.");

            if(plugin.missingBones.Count > 0)
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1f), "Not in the skeleton (can't move): " + string.Join(", ", plugin.missingBones));
            ImGui.Separator();
            ImGui.TextDisabled("Who");
            changed |= ImGui.Checkbox("Yourself", ref config.Self);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Other characters", ref config.Others);

            ImGui.Separator();
            ImGui.TextDisabled("Feel");
            var width = ImGui.GetContentRegionAvail().X * 0.6f;
            ImGui.SetNextItemWidth(width);
            changed |= Percent("Strength", ref config.Strength, 0.1f, 1.5f, "How hard slaps hit and how much grabs pull.");
            ImGui.SetNextItemWidth(width);
            changed |= Percent("Pull limit", ref config.PullLimit, 0.2f, 2.5f, "How far a grab can stretch a part before it stops.");
            ImGui.SetNextItemWidth(width);
            if(config.Bounce > 1f) { config.Bounce = 1f; changed = true; }
            changed |= Percent("Bounce speed", ref config.Bounce, 0.25f, 1f, "100%: quick, tight jiggle. Lower: slower, heavier wobble.");

            ImGui.Spacing();
            if(ImGui.CollapsingHeader("Advanced")) {
                ImGui.SetNextItemWidth(width);
                changed |= ImGui.SliderFloat("Reach", ref config.MaxDistance, 1.5f, 12f, "%.1f m");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far the camera can be from a character (scaled by the character's size).");
                ImGui.SetNextItemWidth(width);
                var ms = (int)MathF.Round(config.ClickTime * 1000);
                if(ImGui.SliderInt("Slap / grab time", ref ms, 80, 500, "%d ms")) { config.ClickTime = ms / 1000f; changed = true; }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("A click shorter than this is a slap; holding longer grabs.");
                if(ImGui.Button("Tuning...")) plugin.tuningWindow.Toggle();
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Every number of every part, to try values live (/slappy tuning).");
            }

            if(changed) plugin.Save();
        }

        private static bool Percent(string label, ref float value, float min, float max, string tip) {
            var percent = (int)MathF.Round(value * 100);
            var changed = ImGui.SliderInt(label, ref percent, (int)(min * 100), (int)(max * 100), "%d%%");
            if(changed) value = percent / 100f;
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
            return changed;
        }

        private void KeyButton(int which, int key, string tip) {
            var capturing = plugin.CapturingKey == which;
            if(ImGui.Button((capturing ? "Press a key... (Esc to cancel)" : KeyName((VirtualKey)key)) + $"###Key{which}"))
                plugin.CapturingKey = capturing ? 0 : which;
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
        }

        private void CaptureKey(Settings config) {
            foreach(var key in Keys.GetValidVirtualKeys()) {
                if(key is VirtualKey.LBUTTON or VirtualKey.RBUTTON or VirtualKey.MBUTTON || !Keys[key]) continue;
                var which = plugin.CapturingKey;
                plugin.CapturingKey = 0;
                if(key == VirtualKey.ESCAPE) return;
                // left / right Ctrl, Shift, Alt count as the plain one
                var chosen = (int)(key switch {
                    VirtualKey.LCONTROL or VirtualKey.RCONTROL => VirtualKey.CONTROL,
                    VirtualKey.LSHIFT or VirtualKey.RSHIFT => VirtualKey.SHIFT,
                    VirtualKey.LMENU or VirtualKey.RMENU => VirtualKey.MENU,
                    _ => key,
                });
                if(which == 2) config.GroupKey = chosen;
                else config.Key = chosen;
                plugin.Save();
                return;
            }
        }

        private static string KeyName(VirtualKey key) => key switch {
            VirtualKey.MENU => "Alt",
            VirtualKey.CONTROL => "Ctrl",
            VirtualKey.SHIFT => "Shift",
            _ => key.ToString().StartsWith("KEY_") ? key.ToString()[4..] : key.ToString(),
        };
    }
}
