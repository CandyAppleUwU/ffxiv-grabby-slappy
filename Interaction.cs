using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Utility;
using SceneCamera = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Camera;
using SceneCameraManager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace GrabbySlappy;

// Holding the key: circles over the parts in reach; click = slap, hold = grab and pull.
public sealed partial class Plugin {
    /// <summary>A part's circle this frame.</summary>
    private readonly record struct Target(nint Actor, int Zone, Vector3 Centre, Vector2 Screen, float Pixels,
        Vector3 Outward, Vector3 SpinAxis, float Size, Quaternion RootRotation, Vector3 RootScale,
        Vector3 SlapWay,    // model space: which way a slap pushes it (zero: away from the camera)
        Vector3 BodyUp);    // model space: the body's up (for the penis's up / down limits)

    private sealed class Press {
        public Target Target;
        public Vector2 StartMouse;
        public double StartTime;
        public bool Grabbing;
        public Target? Pair;          // group grab: the other cheek / breast, moved along with it
    }

    private Press? press;
    private readonly List<Target> targets = new();
    private readonly List<(Vector2 At, float Pixels, double Time)> slapRings = new();
    // the strength slider's 100% is 2x the parts' own push (it used to be the 200% setting)
    private float Strength => config.Strength * 2f;
    internal int CapturingKey;      // 0 = no, 1 = the hold key, 2 = the group key

    // a body on the bind pose of the example character: hip to knee is 0.356 m
    private const float ThighLength = 0.356f;

    private static unsafe bool CameraPosition(out Vector3 position) {
        position = default;
        var manager = SceneCameraManager.Instance();
        if(manager == null) return false;
        SceneCamera* camera = manager->CurrentCamera;
        if(camera == null) return false;
        position = ((SceneObject*)camera)->Position;
        return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
    }

    private static bool InDuty =>
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty56] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty95];

    /// <summary>Cutscenes always work (a duty's cutscene too).</summary>
    private static bool InCutscene =>
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene] ||
        Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.WatchingCutscene78];

    private static bool KeyDown(VirtualKey key) => Keys.IsVirtualKeyValid(key) && Keys[key];

    private void UpdateInteraction() {
        var now = clock.Elapsed.TotalSeconds;
        var group = KeyDown((VirtualKey)config.GroupKey);
        var held = config.Enabled && renderHook != null && renderHook.IsEnabled && CapturingKey == 0 &&
            Client.IsLoggedIn && (KeyDown((VirtualKey)config.Key) || group) &&
            !Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat] &&   // never in combat
            (config.InGpose || !Client.IsGPosing) && (config.InDuty || !InDuty || InCutscene);
        if(!held) {
            if(press != null) Release(now);
            targets.Clear();
            DrawRings(ImGui.GetForegroundDrawList(), now);
            return;
        }
        FindTargets();
        // a see-through window over the whole screen, so clicks go to us and not to the game
        var viewport = ImGuiHelpers.MainViewport;
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var open = ImGui.Begin("##GrabbySlappyOverlay", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoNav);
        ImGui.PopStyleVar();
        if(!open) { ImGui.End(); return; }
        var mouse = ImGui.GetMousePos();
        var draw = ImGui.GetWindowDrawList();
        var hovered = -1;
        var best = float.MaxValue;
        for(var i = 0; i < targets.Count; i++) {
            var distance = Vector2.Distance(mouse, targets[i].Screen);
            if(distance <= targets[i].Pixels && distance / targets[i].Pixels < best) { best = distance / targets[i].Pixels; hovered = i; }
        }
        ImGui.InvisibleButton("##GrabbySlappyArea", viewport.Size);
        // group: the other cheek / breast of the same character goes with it (belly and thighs stay solo)
        var pair = -1;
        if(group && hovered >= 0 && ZoneDef.All[targets[hovered].Zone].Kind is ZoneKind.Butt or ZoneKind.Breasts or ZoneKind.Balls) {
            var other = PartnerZone(targets[hovered].Zone);
            pair = targets.FindIndex(t => t.Actor == targets[hovered].Actor && t.Zone == other);
        }
        if(ImGui.IsItemActivated() && hovered >= 0 && press == null)
            press = new Press { Target = targets[hovered], StartMouse = mouse, StartTime = now, Pair = pair >= 0 ? targets[pair] : null };
        if(press != null) {
            if(!ImGui.IsMouseDown(ImGuiMouseButton.Left)) Release(now);
            else if(!press.Grabbing && (now - press.StartTime > config.ClickTime || Vector2.Distance(mouse, press.StartMouse) > 8 * ImGuiHelpers.GlobalScale)) {
                press.Grabbing = true;
                foreach(var t in press.Pair is { } both ? new[] { press.Target, both } : new[] { press.Target }) {
                    var spring = SpringFor(BodyFor(t.Actor), t.Zone);
                    spring.Held = true;
                    spring.BulgeTarget = -spring.Zone.Squeeze * Strength;
                }
            }
            if(press is { Grabbing: true }) Drag(press, mouse);
        }
        // the circles
        var pink = ImGui.GetColorU32(new Vector4(1f, 0.45f, 0.75f, 0.9f));
        var pinkFill = ImGui.GetColorU32(new Vector4(1f, 0.45f, 0.75f, 0.18f));
        var gold = ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.35f, 0.95f));
        for(var i = 0; i < targets.Count && config.ShowCircles; i++) {
            var t = targets[i];
            var active = press != null && press.Target.Actor == t.Actor &&
                (press.Target.Zone == t.Zone || press.Pair is { } p && p.Zone == t.Zone);
            if(i == hovered || i == pair || active) draw.AddCircleFilled(t.Screen, t.Pixels, pinkFill, 32);
            draw.AddCircle(t.Screen, t.Pixels, active ? gold : pink, 32, active ? 3f : 1.5f);
        }
        if(press is { Grabbing: true } && config.ShowCircles) draw.AddLine(press.StartMouse, mouse, gold, 2f);
        DrawRings(draw, now);
        ImGui.End();
    }

    private void DrawRings(ImDrawListPtr draw, double now) {
        for(var i = slapRings.Count - 1; i >= 0; i--) {
            var (at, pixels, time) = slapRings[i];
            var age = (float)(now - time) / 0.3f;
            if(age >= 1) { slapRings.RemoveAt(i); continue; }
            draw.AddCircle(at, pixels * (1 + age), ImGui.GetColorU32(new Vector4(1f, 0.85f, 0.4f, 1 - age)), 32, 3f);
        }
    }

    /// <summary>The circles of every part in reach: on screen, not too far from the camera, sized to the character.</summary>
    private void FindTargets() {
        targets.Clear();
        if(!CameraPosition(out var camera)) return;
        var self = Objects.LocalPlayer;
        foreach(var obj in Objects) {
            if(!Allowed(obj)) continue;
            // in GPose the world's characters stay behind, hidden, under the GPose copies: only the copies count
            if(Client.IsGPosing && obj.ObjectIndex < 200) continue;
            var isSelf = self != null && (obj.Address == self.Address || (Client.IsGPosing && obj.ObjectIndex >= 200 && obj.Name.TextValue == self.Name.TextValue));
            if(isSelf ? !config.Self : !config.Others) continue;
            if(Vector3.Distance(camera, obj.Position) > config.MaxDistance * 2.5f + 2) continue;
            AddTargets(obj.Address, camera);
        }
    }

    private void AddTargets(nint actor, Vector3 camera) {
        if(!Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return;
        var body = BodyFor(actor);
        try {
            if(!ModelPoint(actor, body, "j_kosi", out var pelvis) || !ModelPoint(actor, body, "j_sebo_a", out var waist) ||
                !ModelPoint(actor, body, "j_sebo_b", out var chest) || !ModelPoint(actor, body, "j_sebo_c", out var upperChest) ||
                !ModelPoint(actor, body, "j_asi_a_l", out var hipL) || !ModelPoint(actor, body, "j_asi_a_r", out var hipR) ||
                !ModelPoint(actor, body, "j_asi_b_l", out var kneeL) || !ModelPoint(actor, body, "j_asi_b_r", out var kneeR)) return;
            // how big the character is, from the length of the thigh (doesn't change with the pose)
            var size = Math.Clamp((Vector3.Distance(hipL, kneeL) + Vector3.Distance(hipR, kneeR)) / 2 / ThighLength * rootScale.Y, 0.3f, 3f);
            // the body's own directions, so circles stay on the right side however it's posed
            var up = SafeNormal(upperChest - pelvis, Vector3.UnitY);
            var left = SafeNormal(hipL - hipR, Vector3.UnitX);
            var forward = SafeNormal(Vector3.Cross(left, up), Vector3.UnitZ);
            var chestUp = SafeNormal(upperChest - chest, up);
            var chestForward = forward;
            if(ModelPoint(actor, body, "j_mune_l", out var muneL) && ModelPoint(actor, body, "j_mune_r", out var muneR))
                chestForward = SafeNormal(Vector3.Cross(SafeNormal(muneL - muneR, left), chestUp), forward);
            void AddCircle(int z, ZoneDef zone, Vector3 centre, Vector3 outward, Vector3 spin, Vector3 slapWay) {
                var world = rootAt + Vector3.Transform(centre * rootScale, rootTurn);
                if(Vector3.Distance(camera, world) > config.MaxDistance * Math.Max(0.6f, size)) return;
                if(!GameGui.WorldToScreen(world, out var screen)) return;
                // the circle's size on screen: its radius, side-on to the camera
                var view = SafeNormal(world - camera, Vector3.UnitZ);
                var side = SafeNormal(Vector3.Cross(view, Vector3.UnitY), Vector3.UnitX);
                if(!GameGui.WorldToScreen(world + side * zone.Radius * size, out var edge)) return;
                var pixels = Math.Clamp(Vector2.Distance(screen, edge), 6f, 400f);
                targets.Add(new Target(actor, z, world, screen, pixels, outward, spin, size, rootTurn, rootScale, slapWay, up));
            }
            for(var z = 0; z < ZoneDef.All.Length; z++) {
                var zone = ZoneDef.All[z];
                if(!config.ZoneOn(zone.Kind)) continue;
                if(zone.Chains != null) {
                    // one circle, near the tip of the first chain the skeleton has (the erect one; the flaccid one if
                    // there's no erect one) - the other chain's bones sit somewhere you can't see; grabbing bends both
                    foreach(var chain in zone.Chains) {
                        if(!ModelPoint(actor, body, chain[0], out var chainBase) ||
                            !ModelPoint(actor, body, chain[^1], out var chainTip)) continue;
                        var along = SafeNormal(chainTip - chainBase, forward);
                        AddCircle(z, zone, Vector3.Lerp(chainBase, chainTip, 0.85f), along, along, Vector3.Zero);
                        break;
                    }
                    continue;
                }
                Vector3 centre, outward, spin;
                var slapWay = Vector3.Zero;
                switch(zone.Kind) {
                    case ZoneKind.Butt:
                        if(!ModelPoint(actor, body, zone.Bone, out var cheek)) continue;
                        outward = -forward;
                        centre = cheek + outward * 0.06f * size - up * 0.01f * size;
                        spin = outward;
                        // a butt slap: from the outside of the cheek in - into the body and toward the middle
                        var toMiddle = zone.Bone.EndsWith("_l", StringComparison.Ordinal) ? -left : left;
                        slapWay = SafeNormal(-outward + toMiddle * 0.6f, -outward);
                        break;
                    case ZoneKind.Breasts:
                        if(!ModelPoint(actor, body, zone.Bone, out var breast)) continue;
                        outward = chestForward;
                        centre = breast + outward * 0.08f * size - chestUp * 0.01f * size;
                        spin = outward;
                        break;
                    case ZoneKind.Balls:
                        if(!ModelPoint(actor, body, zone.Bone, out var ball)) continue;
                        outward = SafeNormal(forward - up, forward);
                        centre = ball + outward * 0.025f * size - up * 0.015f * size;
                        spin = up;
                        break;
                    case ZoneKind.Belly:
                        outward = forward;
                        centre = waist + forward * 0.11f * size - up * 0.03f * size;
                        spin = up;
                        break;
                    default:
                        var leftSide = zone.Bone.EndsWith("_l", StringComparison.Ordinal);
                        var hip = leftSide ? hipL : hipR;
                        var knee = leftSide ? kneeL : kneeR;
                        outward = forward;
                        centre = Vector3.Lerp(hip, knee, 0.35f) + forward * 0.06f * size;
                        spin = SafeNormal(knee - hip, -up);
                        break;
                }
                AddCircle(z, zone, centre, outward, spin, slapWay);
            }
        } finally {
            // nothing touched it: don't keep it
            var any = false;
            foreach(var spring in body.Springs) if(spring != null) { any = true; break; }
            if(!any && press?.Target.Actor != actor) bodies.Remove(actor);
        }
    }

    private static Vector3 SafeNormal(Vector3 v, Vector3 fallback) =>
        v.LengthSquared() > 1e-10f ? Vector3.Normalize(v) : fallback;

    /// <summary>From world space into the character's model space (for a direction or a move).</summary>
    private static Vector3 ToModel(Vector3 world, Target t) =>
        Vector3.Transform(world, Quaternion.Inverse(t.RootRotation)) / new Vector3(
            MathF.Max(t.RootScale.X, 0.01f), MathF.Max(t.RootScale.Y, 0.01f), MathF.Max(t.RootScale.Z, 0.01f));

    /// <summary>Holding: the part follows the mouse, flat to the camera, as far as its limit lets it.</summary>
    private void Drag(Press grab, Vector2 mouse) {
        DragOne(grab, grab.Target, mouse);
        if(grab.Pair is { } both) DragOne(grab, both, mouse);
    }

    private void DragOne(Press grab, Target t, Vector2 mouse) {
        const float step = 0.02f;
        if(!GameGui.WorldToScreen(t.Centre, out var at) ||
            !GameGui.WorldToScreen(t.Centre + Vector3.UnitX * step, out var x) ||
            !GameGui.WorldToScreen(t.Centre + Vector3.UnitY * step, out var y) ||
            !GameGui.WorldToScreen(t.Centre + Vector3.UnitZ * step, out var z)) return;
        var move = GrabRules.ScreenToWorldMove((x - at) / step, (y - at) / step, (z - at) / step, mouse - grab.StartMouse);
        var spring = SpringFor(BodyFor(t.Actor), t.Zone);
        var (offset, turn) = GrabRules.GrabTargets(spring.Zone, ToModel(move, t), t.Outward, t.SpinAxis, t.Size, Strength * config.PullLimit);
        if(spring.Zone.Chains != null) {
            spring.BendDir = t.Outward;
            spring.BendUp = t.BodyUp;
            GrabRules.ClampBend(ref turn, t.Outward, t.BodyUp);
        }
        spring.OffsetTarget = offset;
        spring.TurnTarget = turn;
    }

    private void Release(double now) {
        if(press == null) return;
        var t = press.Target;
        var spring = SpringFor(BodyFor(t.Actor), t.Zone);
        if(press.Grabbing) {
            // let go: it springs back on its own (the pull it had becomes the wobble)
            foreach(var one in press.Pair is { } both ? new[] { t, both } : new[] { t }) {
                var s = SpringFor(BodyFor(one.Actor), one.Zone);
                s.Held = false;
                s.OffsetTarget = s.TurnTarget = Vector3.Zero;
                s.BulgeTarget = 0;
            }
        } else if(press.Pair is { } both) {
            // a group slap: both, full strength
            foreach(var one in new[] { t, both }) {
                GrabRules.Slap(SpringFor(BodyFor(one.Actor), one.Zone), SlapInto(one), one.Outward, one.SpinAxis, one.Size, Strength, random);
                if(config.ShowCircles) slapRings.Add((one.Screen, one.Pixels, now));
            }
        } else {
            // a click: slap, into the body from the camera's side
            var into = SlapInto(t);
            if(spring.Zone.Chains != null) { spring.BendDir = t.Outward; spring.BendUp = t.BodyUp; }   // its limits for the swing
            GrabRules.Slap(spring, into, t.Outward, t.SpinAxis, t.Size, Strength, random);
            // the cheek next to it feels it too, a bit
            var partner = PartnerZone(t.Zone);
            if(partner >= 0 && config.ZoneOn(ZoneDef.All[partner].Kind))
                GrabRules.Slap(SpringFor(BodyFor(t.Actor), partner), t.SlapWay != Vector3.Zero ? -t.Outward : into, t.Outward, t.SpinAxis, t.Size, Strength * 0.35f, random);
            if(config.ShowCircles) slapRings.Add((t.Screen, t.Pixels, now));
        }
        press = null;
    }

    /// <summary>Which way a slap pushes (model space): the part's own way (a butt cheek: from outside in),
    /// or else away from the camera.</summary>
    private static Vector3 SlapInto(Target t) {
        if(t.SlapWay != Vector3.Zero) return t.SlapWay;
        var into = CameraPosition(out var camera) ? SafeNormal(t.Centre - camera, -t.Outward) : -t.Outward;
        return ToModel(into, t);
    }

    private static int PartnerZone(int zone) {
        var def = ZoneDef.All[zone];
        if(def.Kind is ZoneKind.Belly or ZoneKind.Penis) return -1;
        for(var i = 0; i < ZoneDef.All.Length; i++) if(i != zone && ZoneDef.All[i].Kind == def.Kind) return i;
        return -1;
    }

    private void EndGrab() {
        if(press == null) return;
        foreach(var one in press.Pair is { } both ? new[] { press.Target, both } : new[] { press.Target }) {
            if(!bodies.TryGetValue(one.Actor, out var body) || body.Springs[one.Zone] is not { } spring) continue;
            spring.Held = false;
            spring.OffsetTarget = spring.TurnTarget = Vector3.Zero;
            spring.BulgeTarget = 0;
        }
        press = null;
    }
}
