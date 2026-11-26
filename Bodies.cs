using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using Skeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GrabbySlappy;

// The characters being touched: their springs, and writing them onto the bones every frame.
public sealed partial class Plugin {
    /// <summary>One character's springs and where its bones are in its skeleton.</summary>
    private sealed class Body {
        public nint Actor;
        public nint Skeleton;                      // hkaSkeleton*, to notice a redraw
        public readonly Dictionary<string, int> Index = new();
        public readonly BoneSpring?[] Springs = new BoneSpring?[ZoneDef.All.Length];
        public readonly Dictionary<int, Written> Last = new();   // by bone index
        public readonly BoneSpring[][]?[] Links = new BoneSpring[][]?[ZoneDef.All.Length];  // chain parts: a spring per link
    }

    /// <summary>What was written onto a bone last frame, and what was there before: when the game didn't pose the
    /// bone again since (a frozen pose), the old base is used, so the offset isn't added twice.</summary>
    private struct Written {
        public bool Valid;
        public hkQsTransformf Base, Result;
    }

    private readonly Dictionary<nint, Body> bodies = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private double lastStep;
    private readonly Random random = new();
    // the bounce slider's 100% is 1.5x the parts' own spring speeds (it used to be the 150% setting)
    private const float BounceScale = 1.5f;
    internal readonly HashSet<string> missingBones = new();

    /// <summary>The body's pose (the main skeleton: everything we touch is in it).</summary>
    private static unsafe hkaPose* Pose(nint actor, out Skeleton* skeleton) {
        skeleton = null;
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return null;
        var characterBase = (CharacterBase*)draw;
        if(characterBase->GetModelType() != CharacterBase.ModelType.Human) return null;
        skeleton = characterBase->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount < 1) return null;
        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if(pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length > 4096) return null;
        return pose;
    }

    private static unsafe int BoneIndex(Body body, hkaPose* pose, string name) {
        if(body.Skeleton != (nint)pose->Skeleton) {
            body.Skeleton = (nint)pose->Skeleton;
            body.Index.Clear();
            body.Last.Clear();
        }
        if(body.Index.TryGetValue(name, out var index)) return index;
        index = -1;
        var bones = pose->Skeleton->Bones;
        for(var i = 0; i < bones.Length; i++)
            if(string.Equals(bones[i].Name.String, name, StringComparison.Ordinal)) { index = i; break; }
        body.Index[name] = index;
        return index;
    }

    private Body BodyFor(nint actor) {
        if(!bodies.TryGetValue(actor, out var body)) bodies[actor] = body = new Body { Actor = actor };
        return body;
    }

    private BoneSpring SpringFor(Body body, int zone) => body.Springs[zone] ??= new BoneSpring(DefFor(zone));

    /// <summary>The part as set up now: the Rue belly and thigh jiggle bone options swap in their soft bones.</summary>
    private ZoneDef DefFor(int zone) {
        var def = ZoneDef.All[zone];
        if(def.Kind == ZoneKind.Belly && config.RueBelly) return ZoneDef.RueBelly;
        if(def.Kind == ZoneKind.Thighs && config.ThighJiggleBones)
            return def.Bone.EndsWith("_l", StringComparison.Ordinal) ? ZoneDef.SoftThighs[0] : ZoneDef.SoftThighs[1];
        return def;
    }

    /// <summary>Every frame, after the game has posed everyone: move the springs on and put them on the bones.</summary>
    private unsafe void StepAndApply() {
        var now = clock.Elapsed.TotalSeconds;
        var dt = (float)Math.Clamp(now - lastStep, 0, 0.05);
        lastStep = now;
        if(bodies.Count == 0) return;
        var alive = new HashSet<nint>();
        foreach(var obj in Objects) alive.Add(obj.Address);
        List<nint>? gone = null;
        foreach(var (actor, body) in bodies) {
            var any = false;
            foreach(var spring in body.Springs) if(spring != null) { any = true; break; }
            if(!any || !alive.Contains(actor)) { (gone ??= new()).Add(actor); continue; }
            var pose = Pose(actor, out _);
            if(pose == null || pose->ModelInSync == 0) continue;
            for(var z = 0; z < body.Springs.Length; z++) {
                if(body.Springs[z] is not { } spring) continue;
                if(dt > 0) spring.Step(dt, config.Bounce * BounceScale);
                if(spring.Zone.Chains != null) {
                    if(!ApplyChain(body, pose, z, spring, dt)) { body.Springs[z] = null; body.Links[z] = null; }
                    continue;
                }
                var index = BoneIndex(body, pose, spring.Zone.Bone);
                if(index < 0) {
                    // say so once: this body's skeleton doesn't have that bone
                    if(missingBones.Add(spring.Zone.Bone)) Log.Warning($"{spring.Zone.Bone} isn't in the skeleton of {actor:X} - nothing to move.");
                    body.Springs[z] = null;
                    continue;
                }
                if(!spring.Held && spring.Resting) { body.Springs[z] = null; continue; }
                var bone = pose->AccessBoneModelSpace(index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var start = StartOf(body, index, *bone);
                var turn = spring.Rotation;
                var grow = 1 + spring.Bulge;
                var pivot = ToVector(start.Translation);
                var result = Moved(start, pivot, pivot + spring.Offset, turn, grow);
                *bone = result;
                body.Last[index] = new Written { Valid = true, Base = start, Result = result };
                // the bones hanging off it go along, turning round the same point
                foreach(var name in spring.Zone.Carry) {
                    var childIndex = BoneIndex(body, pose, name);
                    if(childIndex < 0) continue;   // not every skeleton has every soft bone
                    var child = pose->AccessBoneModelSpace(childIndex, hkaPose.PropagateOrNot.DontPropagate);
                    if(child == null) continue;
                    var childStart = StartOf(body, childIndex, *child);
                    var childResult = Moved(childStart, pivot, pivot + spring.Offset, turn, grow);
                    *child = childResult;
                    body.Last[childIndex] = new Written { Valid = true, Base = childStart, Result = childResult };
                }
            }
        }
        if(gone != null) foreach(var actor in gone) bodies.Remove(actor);
    }

    /// <summary>
    /// A chain (the penis): each link has its own spring chasing its share of the part's bend - the links further out
    /// are slower, so the tip trails the base like a snake. Then the chain is posed from the base out: each link turns
    /// with everything before it, plus its own bend. False once it has all settled.
    /// </summary>
    private unsafe bool ApplyChain(Body body, hkaPose* pose, int zone, BoneSpring driver, float dt) {
        var chains = driver.Zone.Chains!;
        var links = body.Links[zone] ??= Array.ConvertAll(chains, chain => {
            var springs = new BoneSpring[chain.Length];
            for(var i = 0; i < chain.Length; i++) {
                var along = chain.Length > 1 ? (float)i / (chain.Length - 1) : 0;
                springs[i] = new BoneSpring(driver.Zone with { Frequency = driver.Zone.Frequency * (1.15f - 0.6f * along), Damping = 0.16f });
            }
            return springs;
        });
        // never past its limits (a slap's swing included); hitting one takes the speed out of that way
        if(GrabRules.ClampBend(ref driver.Turn, driver.BendDir, driver.BendUp)) driver.Spin *= 0.3f;
        var moving = !driver.Resting || driver.Held;
        for(var c = 0; c < chains.Length; c++) {
            var names = chains[c];
            var springs = links[c];
            var share = 1f / names.Length;
            foreach(var link in springs) {
                link.TurnTarget = driver.Turn * share;
                if(dt > 0) link.Step(dt, config.Bounce * BounceScale);
                if(!link.Resting) moving = true;
            }
            var turnBefore = Quaternion.Identity;
            Vector3 startBefore = default, placedBefore = default;
            for(var i = 0; i < names.Length; i++) {
                var index = BoneIndex(body, pose, names[i]);
                if(index < 0) break;   // this skeleton's chain is shorter (or missing)
                var bone = pose->AccessBoneModelSpace(index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) break;
                var start = StartOf(body, index, *bone);
                var startAt = ToVector(start.Translation);
                var placed = i == 0 ? startAt : placedBefore + Vector3.Transform(startAt - startBefore, turnBefore);
                var turn = Quaternion.Normalize(turnBefore * springs[i].Rotation);
                var result = start;
                result.Translation.X = placed.X; result.Translation.Y = placed.Y; result.Translation.Z = placed.Z;
                var rotation = Quaternion.Normalize(turn * new Quaternion(start.Rotation.X, start.Rotation.Y, start.Rotation.Z, start.Rotation.W));
                result.Rotation.X = rotation.X; result.Rotation.Y = rotation.Y;
                result.Rotation.Z = rotation.Z; result.Rotation.W = rotation.W;
                *bone = result;
                body.Last[index] = new Written { Valid = true, Base = start, Result = result };
                turnBefore = turn;
                startBefore = startAt;
                placedBefore = placed;
            }
        }
        return moving;
    }

    /// <summary>Where to start from: the bone as the game posed it - or, if the game didn't pose it again since our
    /// last change (a frozen pose), what it was before that change, so the offset isn't added twice.</summary>
    private static hkQsTransformf StartOf(Body body, int index, hkQsTransformf current) =>
        body.Last.TryGetValue(index, out var last) && last.Valid && Same(current, last.Result) ? last.Base : current;

    private static Vector3 ToVector(in FFXIVClientStructs.Havok.Common.Base.Math.Vector.hkVector4f v) => new(v.X, v.Y, v.Z);

    /// <summary>A bone turned by <paramref name="turn"/> and grown by <paramref name="grow"/> round
    /// <paramref name="pivot"/>, which itself moves to <paramref name="movedPivot"/>.</summary>
    private static hkQsTransformf Moved(hkQsTransformf start, Vector3 pivot, Vector3 movedPivot, Quaternion turn, float grow) {
        var result = start;
        var at = movedPivot + Vector3.Transform((ToVector(start.Translation) - pivot) * grow, turn);
        result.Translation.X = at.X; result.Translation.Y = at.Y; result.Translation.Z = at.Z;
        var rotation = Quaternion.Normalize(turn * new Quaternion(start.Rotation.X, start.Rotation.Y, start.Rotation.Z, start.Rotation.W));
        result.Rotation.X = rotation.X; result.Rotation.Y = rotation.Y;
        result.Rotation.Z = rotation.Z; result.Rotation.W = rotation.W;
        result.Scale.X *= grow; result.Scale.Y *= grow; result.Scale.Z *= grow;
        return result;
    }

    private static bool Same(in hkQsTransformf a, in hkQsTransformf b) =>
        a.Translation.X == b.Translation.X && a.Translation.Y == b.Translation.Y && a.Translation.Z == b.Translation.Z &&
        a.Rotation.X == b.Rotation.X && a.Rotation.Y == b.Rotation.Y && a.Rotation.Z == b.Rotation.Z && a.Rotation.W == b.Rotation.W &&
        a.Scale.X == b.Scale.X && a.Scale.Y == b.Scale.Y && a.Scale.Z == b.Scale.Z;

    /// <summary>The character's root (model space to world): position, turn and scale.</summary>
    private static unsafe bool Root(nint actor, out Vector3 position, out Quaternion rotation, out Vector3 scale) {
        position = default; rotation = Quaternion.Identity; scale = Vector3.One;
        if(Pose(actor, out var skeleton) == null || skeleton == null) return false;
        var transform = skeleton->Transform;
        position = (Vector3)transform.Position;
        rotation = transform.Rotation;
        scale = (Vector3)transform.Scale;
        return float.IsFinite(position.X) && float.IsFinite(rotation.W) && scale.Y > 0.01f;
    }

    /// <summary>A bone's position in model space, as posed now.</summary>
    private static unsafe bool ModelPoint(nint actor, Body body, string name, out Vector3 position) {
        position = default;
        var pose = Pose(actor, out _);
        if(pose == null) return false;
        var index = BoneIndex(body, pose, name);
        if(index < 0) return false;
        var model = pose->GetSyncedPoseModelSpace();
        if(model == null || index >= model->Length) return false;
        var t = (*model)[index].Translation;
        position = new Vector3(t.X, t.Y, t.Z);
        return float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
    }

    /// <summary>Lalafell are left out (they look like children).</summary>
    private static unsafe bool Allowed(IGameObject obj) {
        if(obj is not ICharacter) return false;
        var character = (GameCharacter*)obj.Address;
        return character->DrawData.CustomizeData.Race != 3;
    }
}
