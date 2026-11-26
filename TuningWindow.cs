using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace GrabbySlappy;

public sealed partial class Plugin {
    /// <summary>
    /// Tuning: every number of every part, live. Changes apply from the next touch. Nothing is saved - "Copy values"
    /// puts them all on the clipboard to paste back to whoever sets the defaults.
    /// </summary>
    private sealed class TuningWindow : Window {
        private readonly Plugin plugin;
        private int selected;

        // what each part started with, for "Reset"
        private static readonly ZoneDef[] DefaultAll = (ZoneDef[])ZoneDef.All.Clone();
        private static readonly ZoneDef DefaultRue = ZoneDef.RueBelly;
        private static readonly ZoneDef[] DefaultSoft = (ZoneDef[])ZoneDef.SoftThighs.Clone();
        private static readonly (float Up, float Down, float Side) DefaultBend = (GrabRules.BendUp, GrabRules.BendDown, GrabRules.BendSide);

        public TuningWindow(Plugin plugin) : base("Slappy & Grabby Tuning###GrabbySlappyTuning") {
            this.plugin = plugin;
            Size = new Vector2(460, 620);
            SizeCondition = ImGuiCond.FirstUseEver;
        }

        /// <summary>A tunable part: its name and every zone it covers (left and right together).</summary>
        private sealed record Part(string Label, List<(Func<ZoneDef> Get, Action<ZoneDef> Set)> Zones);

        /// <summary>The parts, left and right grouped: Butt, Breasts, Belly, Thighs, Penis, Balls, Rue belly, Thigh jiggle bones.</summary>
        private static List<Part> Parts() {
            var parts = new List<Part>();
            Part For(string label) {
                var part = parts.Find(p => p.Label == label);
                if(part == null) parts.Add(part = new Part(label, new()));
                return part;
            }
            for(var i = 0; i < ZoneDef.All.Length; i++) {
                var index = i;
                var label = ZoneDef.All[i].Kind switch {
                    ZoneKind.Belly => "Vanilla Belly", ZoneKind.Thighs => "Vanilla Thighs", var kind => kind.ToString(),
                };
                For(label).Zones.Add((() => ZoneDef.All[index], d => ZoneDef.All[index] = d));
            }
            For("Rue belly").Zones.Add((() => ZoneDef.RueBelly, d => ZoneDef.RueBelly = d));
            for(var i = 0; i < ZoneDef.SoftThighs.Length; i++) {
                var index = i;
                For("Thigh jiggle bones").Zones.Add((() => ZoneDef.SoftThighs[index], d => ZoneDef.SoftThighs[index] = d));
            }
            return parts;
        }

        public override void Draw() {
            var parts = Parts();
            selected = Math.Clamp(selected, 0, parts.Count - 1);
            ImGui.TextWrapped("Changes apply from the next grab or slap. They are not saved: use Copy values and send them over.");
            if(ImGui.Button("Copy values")) ImGui.SetClipboardText(Dump(parts));
            ImGui.SameLine();
            if(ImGui.Button("Reset all")) {
                Array.Copy(DefaultAll, ZoneDef.All, DefaultAll.Length);
                ZoneDef.RueBelly = DefaultRue;
                Array.Copy(DefaultSoft, ZoneDef.SoftThighs, DefaultSoft.Length);
                (GrabRules.BendUp, GrabRules.BendDown, GrabRules.BendSide) = DefaultBend;
            }
            ImGui.Separator();

            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("##Part", parts[selected].Label)) {
                for(var i = 0; i < parts.Count; i++)
                    if(ImGui.Selectable(parts[i].Label, i == selected)) selected = i;
                ImGui.EndCombo();
            }

            var def = parts[selected].Zones[0].Get();
            var changed = false;
            var r = def.Radius; var f = def.Frequency; var d = def.Damping; var pull = def.MaxPull * 100; var angle = def.MaxAngle;
            var move = def.MoveShare; var tilt = def.TiltShare; var kick = def.SlapKick; var spin = def.SlapSpin;
            var bulge = def.SlapBulge * 100; var squeeze = def.Squeeze * 100; var limit = def.PullLimit * 100;
            ImGui.TextDisabled("Feel");
            changed |= Slider("Bounce speed (Hz)", ref f, 0.3f, 8f, "%.2f", "How fast it wobbles (before the Bounce speed setting).");
            changed |= Slider("Damping", ref d, 0.02f, 1f, "%.2f", "0 = wobbles forever, 1 = no wobble at all.");
            ImGui.TextDisabled("Grab");
            changed |= Slider("Pull limit (%)", ref limit, 5f, 300f, "%.0f", "This part's share of the Pull limit setting.");
            changed |= Slider("Max slide (cm)", ref pull, 0f, 20f, "%.1f", "How far the bone itself can be moved.");
            changed |= Slider("Max angle (deg)", ref angle, 0f, 120f, "%.0f", "How far it can tilt / twist / bend.");
            changed |= Slider("Slide share", ref move, 0f, 2f, "%.2f", "How much of a drag moves it.");
            changed |= Slider("Tilt share", ref tilt, 0f, 3f, "%.2f", "How much of a drag tilts / twists / bends it.");
            changed |= Slider("Squeeze (%)", ref squeeze, 0f, 20f, "%.1f", "How much it squashes while held.");
            ImGui.TextDisabled("Slap");
            changed |= Slider("Push (m/s)", ref kick, 0f, 5f, "%.2f", "How hard a slap pushes it.");
            changed |= Slider("Swing (deg)", ref spin, 0f, 60f, "%.0f", "How much a slap swings / twists it.");
            changed |= Slider("Bulge (%)", ref bulge, 0f, 30f, "%.1f", "How much a slap squashes it (it springs back out).");
            ImGui.TextDisabled("Circle");
            changed |= Slider("Circle size (m)", ref r, 0.02f, 0.3f, "%.3f", "The circle's radius on a normal-sized character.");
            if(changed) {
                var updated = def with {
                    Radius = r, Frequency = f, Damping = d, MaxPull = pull / 100, MaxAngle = angle, MoveShare = move, TiltShare = tilt,
                    SlapKick = kick, SlapSpin = spin, SlapBulge = bulge / 100, Squeeze = squeeze / 100, PullLimit = limit / 100,
                };
                // left and right get the same numbers (each keeps its own bones)
                foreach(var (get, set) in parts[selected].Zones) {
                    var own = get();
                    set(updated with { Name = own.Name, Bone = own.Bone, Carry = own.Carry, Chains = own.Chains, Kind = own.Kind });
                }
            }

            if(def.Chains != null) {
                ImGui.Separator();
                ImGui.TextDisabled("Bend limits (degrees)");
                Slider("Up", ref GrabRules.BendUp, 0f, 179f, "%.0f", "Toward the belly.");
                Slider("Down", ref GrabRules.BendDown, 0f, 179f, "%.0f", "Away from the belly.");
                Slider("Sides", ref GrabRules.BendSide, 0f, 179f, "%.0f", "Left and right.");
                ImGui.TextDisabled("(The penis's Max angle above isn't used: these limits are.)");
            }
        }

        private static bool Slider(string label, ref float value, float min, float max, string format, string tip) {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
            var changed = ImGui.SliderFloat(label, ref value, min, max, format);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip + "\nCtrl+click to type a value.");
            return changed;
        }

        private static string Dump(List<Part> parts) {
            var text = new StringBuilder("Slappy & Grabby tuning\n");
            foreach(var part in parts) {
                var label = part.Label;
                var d = part.Zones[0].Get();
                text.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{label}: hz {d.Frequency:0.##}, damping {d.Damping:0.##}, pull limit {d.PullLimit * 100:0}%, slide {d.MaxPull * 100:0.#} cm, " +
                    $"angle {d.MaxAngle:0}, slide share {d.MoveShare:0.##}, tilt share {d.TiltShare:0.##}, squeeze {d.Squeeze * 100:0.#}%, " +
                    $"push {d.SlapKick:0.##}, swing {d.SlapSpin:0}, bulge {d.SlapBulge * 100:0.#}%, circle {d.Radius:0.###}\n"));
            }
            text.Append(string.Create(CultureInfo.InvariantCulture,
                $"Penis bend: up {GrabRules.BendUp:0}, down {GrabRules.BendDown:0}, sides {GrabRules.BendSide:0}\n"));
            return text.ToString();
        }
    }
}
