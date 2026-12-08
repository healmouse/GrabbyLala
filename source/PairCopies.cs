using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// A synced pair you lead by the hand, on your screen: a copy of them (like an NPC's - placed and animated by you, so
// nothing jitters) with everything Mare has put on the real one carried over locally: their mods and outfit (the copy
// is linked to them in Penumbra - Glamourer follows that), their body (their Customize+ profile, put on the copy for
// the while), their heels (drawn as high). The real one is hidden and really walks along underneath.
public sealed partial class Plugin {
    /// <summary>Penumbra: the copy is a copy of them (their collection - Mare's for them - and so their mods, Glamourer
    /// their outfit).</summary>
    private void LinkCopy(int copyIndex, int originalIndex) {
        foreach(var label in new[] { "Penumbra.SetCutsceneParentIndex.V5", "Penumbra.SetCutsceneParentIndex" })
            try {
                var result = Interface.GetIpcSubscriber<int, int, int>(label).InvokeFunc(copyIndex, originalIndex);
                CloneSay($"Penumbra: copy (object {copyIndex}) linked to them (object {originalIndex}): {result}");
                return;
            } catch(Exception) { }
        CloneSay("couldn't link the copy to them in Penumbra (Penumbra missing?) - it may show without their mods");
    }

    private readonly System.Collections.Generic.Dictionary<nint, string> bodyScales = new();   // (a pair's profile, by the real one)

    /// <summary>Customize+: the profile on them (Mare's) put on the copy too, for as long as it's there.</summary>
    private unsafe void CopyBodyScale(int fromIndex, int toIndex, nint original) {
        try {
            var (code, id) = Interface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter").InvokeFunc((ushort)fromIndex);
            if(id is not { } profile) { CloneSay($"Customize+: no profile on them (code {code})"); return; }
            var (code2, json) = Interface.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId").InvokeFunc(profile);
            if(string.IsNullOrEmpty(json)) { CloneSay($"Customize+: their profile couldn't be read (code {code2})"); return; }
            bodyScales[original] = json;
            var (code3, _) = Interface.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter").InvokeFunc((ushort)toIndex, json);
            CloneSay($"Customize+: their profile on the copy (code {code3})");
        } catch(Exception ex) {
            CloneSay($"Customize+ not reachable ({ex.GetType().Name}) - the copy has no body scaling");
        }
    }

    /// <summary>The copy gone: the real one's profile put back on it (Customize+ keeps one temporary profile per character
    /// name - the copy shares the name, so the copy's taking it over took it off the real one).</summary>
    private unsafe void RestoreBodyScale(nint original) {
        if(!bodyScales.Remove(original, out var json) || original == 0) return;
        try {
            var (code, _) = Interface.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter")
                .InvokeFunc(((GameObjectStruct*)original)->ObjectIndex, json);
            CloneSay($"Customize+: their profile back on the real one (code {code})");
        } catch(Exception) { }
    }

    // the real one out of sight, but still drawn (so the game and Mare treat them as ever - Mare keeps putting their
    // changes on them): shrunk to nothing and drawn right at the copy's head - targeting them, you look at the copy's
    // face, and the target arrow sits over the copy (their name plate is blanked: HideHiddenNamePlates)
    private const int Invisible = (1 << 1) | (1 << 11);
    private const float Tiny = 0.001f;

    private unsafe void HideReal(NpcClone c, Vector3? copyNow = null) {
        var obj = (GameObjectStruct*)c.Original;
        var flags = (int*)&obj->RenderFlags;
        if((*flags & Invisible) != 0) *flags &= ~Invisible;   // (an older version's way of hiding them - undone)
        if(!c.Shrunk) { c.RealScale = obj->Scale > 0.01f ? obj->Scale : 1f; c.Shrunk = true; }
        obj->Scale = Tiny;
        if(obj->DrawObject != null) obj->DrawObject->Object.Scale = new Vector3(Tiny);
        // where the copy's head is (else about head height over it)
        // (its head over where it stands, from its skeleton - posed a frame ago, so only that height and lean is taken
        // from it; where it stands is where it's put this frame - not a frame behind)
        var copy = (GameObjectStruct*)c.Clone;
        var headOver = new Vector3(0, 1.5f, 0);
        var pose = Pose(c.Clone, out _);
        if(pose != null && Root(c.Clone, out var at, out var turn, out var size) &&
            Read(pose, BoneIndex(BodyFor(c.Clone), pose, "j_kao"), out var face, out _)) headOver = at + Vector3.Transform(face * size, turn) - (Vector3)copy->Position;
        var head = (copyNow ?? (Vector3)copy->Position) + headOver;
        // which way an offset comes out for them: what the game drew against where they stand - both as of now (their
        // moving doesn't muddle it) - against what was written
        // (learned only while they stand still - another player's drawn spot is smoothed over the network while they
        // move, so drawn and real don't line up then; and it's one of the two ways the game does it: plain world
        // directions, or turned with their facing - settled after three readings agree; till then, plain world)
        var real = (Vector3)obj->Position;
        var realStep = real - c.HideLastReal;
        var still = realStep.Length() < 0.005f;
        if(realStep.Length() > 0.6f) realStep = Vector3.Zero;   // (a jump in what the server says: not a step)
        c.HideLastReal = real;
        // (what's written now is drawn next frame - by then both have moved on: aimed where they'll be, or the hidden
        // one trails a step behind the copy, and your head turns to it)
        var headStep = head - c.HideLastHead;
        if(headStep.Length() > 0.6f) headStep = Vector3.Zero;
        c.HideLastHead = head;
        // moving: not a footstep from them (the copy's are the ones to hear) - the standing idle on them meanwhile
        var speed = new Vector3(realStep.X, 0, realStep.Z).Length() / Math.Max(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f);
        c.RealSpeed += (speed - c.RealSpeed) * 0.2f;
        SilenceReal(c, c.RealSpeed > 0.3f);
        if(obj->DrawObject != null && still && c.HideMode == 0) {
            var shown = (Vector3)obj->DrawObject->Object.Position - real;
            shown.Y = 0;
            var written = c.HideWritten;
            written.Y = 0;
            if(written.Length() > 0.1f && shown.Length() > written.Length() * 0.5f) {
                var angle = WrapAngle(MathF.Atan2(shown.X, shown.Z) - MathF.Atan2(written.X, written.Z));
                var vote = MathF.Abs(angle) < 0.35f ? 1 : MathF.Abs(WrapAngle(angle - obj->Rotation)) < 0.35f ? 2 : 0;
                if(vote != 0 && vote == c.HideVote) c.HideVotes++; else { c.HideVote = vote; c.HideVotes = vote != 0 ? 1 : 0; }
                if(c.HideVotes >= 3) { c.HideMode = vote; CloneSay($"copy #{c.Index}: the hidden real one's offset goes {(vote == 1 ? "in world directions" : "with their facing")}"); }
            }
        }
        c.HideAngle = c.HideMode == 2 ? obj->Rotation : 0;
        var wanted = (head + headStep) - (real + realStep);
        var write = Vector3.Transform(new Vector3(wanted.X, 0, wanted.Z), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -c.HideAngle));
        write.Y = wanted.Y;
        obj->SetDrawOffset(write.X, write.Y, write.Z);
        c.HideWritten = write;
    }

    /// <summary>The hidden real one moving: their walk / run (and its footsteps) swapped for the standing idle - no one
    /// sees them, but everyone hears footsteps. Stopped: their own animation again (emotes come through to the copy).</summary>
    private unsafe void SilenceReal(NpcClone c, bool silence) {
        var character = (CharacterStruct*)c.Original;
        // (their standing animation - their idle pose - remembered while they stand as themselves)
        if(!c.Silenced && character->Mode == CharacterModes.Normal) {
            var standing = character->Timeline.TimelineSequencer.GetSlotTimeline(0);
            if(standing != 0 && !MovementTimeline(standing)) c.StandingBase = standing;
        }
        if(silence && !c.Silenced) {
            LockAnim(character, c.Silence);
            character->Timeline.BaseOverride = Idle;
            character->Timeline.TimelineSequencer.PlayTimeline(Idle);
            c.Silenced = true;
        } else if(!silence && c.Silenced) {
            character->Timeline.BaseOverride = 0;
            UnlockAnim(character, c.Silence);
            c.Silenced = false;
            // (the game doesn't start a player's standing animation again on its own: it'd stay on the plain idle - and
            // their copy, mirroring it, lose their idle pose)
            if(c.StandingBase != 0 && character->Mode == CharacterModes.Normal) character->Timeline.TimelineSequencer.PlayTimeline(c.StandingBase);
        }
    }

    private unsafe void ShowReal(NpcClone c) {
        SilenceReal(c, false);
        var obj = (GameObjectStruct*)c.Original;
        var flags = (int*)&obj->RenderFlags;
        *flags &= ~Invisible;
        obj->SetDrawOffset(0, 0, 0);
        if(c.Shrunk) {
            obj->Scale = c.RealScale;
            if(obj->DrawObject != null) obj->DrawObject->Object.Scale = new Vector3(c.RealScale);
            c.Shrunk = false;
        }
    }

    /// <summary>Every frame, a pair's copy that took over: targeting it targets them (the copy is only on your screen -
    /// you look at them, the game knows who you mean); and what Mare puts on them (outfit, mods, body) goes onto the copy.</summary>
    private unsafe void KeepPairCopy(NpcClone c, float dt) {
        if(c.Original == 0 || !OriginalAlive(c)) return;
        var real = (GameObjectStruct*)c.Original;
        // targets: the copy -> them
        IGameObject? them = null;
        foreach(var o in Objects) if(o.Address == c.Original) { them = o; break; }
        if(them != null) {
            if(Targets.Target?.Address == c.Clone) Targets.Target = them;
            if(Targets.SoftTarget?.Address == c.Clone) Targets.SoftTarget = them;
            if(Targets.MouseOverTarget?.Address == c.Clone) Targets.MouseOverTarget = them;
            if(Targets.FocusTarget?.Address == c.Clone) Targets.FocusTarget = them;
        }
        // their target on the copy: whoever the real one targets, the copy does - and turns its head to them, as an NPC
        // does to people near it (one hidden behind its own copy: that copy)
        var realCharacter = (CharacterStruct*)c.Original;
        var targetId = (ulong)realCharacter->TargetId;
        if(targetId != 0)
            foreach(var other in npcClones)
                if(other.Pair && other.Swapped && other.Original != 0 && other != c && (ulong)((GameObjectStruct*)other.Original)->GetGameObjectId() == targetId) {
                    targetId = (ulong)((GameObjectStruct*)other.Clone)->GetGameObjectId();
                    break;
                }
        var copyCharacter = (CharacterStruct*)c.Clone;
        if((ulong)copyCharacter->TargetId != targetId) {
            copyCharacter->TargetId = targetId;
            CloneSay($"copy #{c.Index} now targets {(targetId == 0 ? "nobody" : $"{targetId:X}")} (as the real one does)");
        }
        // the copy being drawn again (hidden one frame, drawn the next - Penumbra / Glamourer put theirs on as it's made)
        var copy = (GameObjectStruct*)c.Clone;
        if(c.RedrawStage == 1) { copy->EnableDraw(); c.RedrawStage = 0; return; }
        // their changes: a new draw object (Mare / Penumbra redrew them - new mods), another outfit or body, another
        // Customize+ profile - carried over once it's settled a moment (Mare can redraw a few times in a row)
        var changed = (nint)real->DrawObject != c.WatchedDraw && c.WatchedDraw != 0;
        if(c.WatchedDraw == 0) c.WatchedDraw = (nint)real->DrawObject;
        c.LookCheck += dt;
        if(c.LookCheck > 0.5f) {
            c.LookCheck = 0;
            var look = LookOf((CharacterStruct*)c.Original);
            if(c.WatchedLook == null) c.WatchedLook = look;
            else if(!LooksRight((CharacterStruct*)c.Original, c.WatchedLook)) changed = true;
        }
        if(changed) { c.ChangedFor = 0; c.WatchedDraw = (nint)real->DrawObject; }
        if(c.ChangedFor < 0) return;
        c.ChangedFor += dt;
        if(c.ChangedFor < 0.6f || real->DrawObject == null) return;
        c.ChangedFor = -1;
        // carried over: their look, their mods (the copy drawn again), their body
        var newLook = LookOf((CharacterStruct*)c.Original);
        c.WatchedLook = newLook;
        c.WatchedDraw = (nint)real->DrawObject;
        c.Look = newLook;
        ApplyLook((CharacterStruct*)c.Clone, newLook);
        c.Lift = Math.Clamp(real->DrawObject->Object.Position.Y - real->Position.Y - c.HideWritten.Y, -0.1f, 0.6f);
        if(led.TryGetValue(c.Clone, out var l)) l.Lift = c.Lift;
        copy->DisableDraw();
        c.RedrawStage = 1;
        CloneSay($"their look changed (Mare?) - the copy made again with it (lifted {c.Lift:0.00})");
    }

    /// <summary>Name plates: a pair's real one, hidden while their copy walks with you, shows none (you see the copy).</summary>
    private void HideHiddenNamePlates(Dalamud.Game.Gui.NamePlate.INamePlateUpdateContext context,
        System.Collections.Generic.IReadOnlyList<Dalamud.Game.Gui.NamePlate.INamePlateUpdateHandler> handlers) {
        if(npcClones.Count == 0) return;
        foreach(var h in handlers) {
            var address = h.GameObject?.Address ?? 0;
            if(address == 0) continue;
            var hidden = false;
            foreach(var c in npcClones) if(c.Pair && c.Swapped && c.Original == address) { hidden = true; break; }
            if(!hidden) continue;
            // (Dalamud's name plate writing can fail - a game update - and it's every frame: tried, quietly)
            try {
                h.VisibilityFlags = 0;
                h.MarkerIconId = 0;
                h.NameIconId = 0;
                h.RemoveName();
                h.RemoveTitle();
                h.RemoveFreeCompanyTag();
                h.RemoveStatusPrefix();
                h.RemoveTargetSuffix();
                h.RemoveLevelPrefix();
            } catch(Exception) { }
        }
    }

    /// <summary>After the game's own name plate update: a hidden real one's whole plate switched off - the target arrow
    /// over them is part of it (switched off after the game's update, so it can't put it back for that frame).</summary>
    private unsafe void HideHiddenPlateNodes(Dalamud.Game.Gui.NamePlate.INamePlateUpdateContext context,
        System.Collections.Generic.IReadOnlyList<Dalamud.Game.Gui.NamePlate.INamePlateUpdateHandler> handlers) {
        if(npcClones.Count == 0) return;
        foreach(var h in handlers) {
            var address = h.GameObject?.Address ?? 0;
            if(address == 0) continue;
            var hidden = false;
            foreach(var c in npcClones) if(c.Pair && c.Swapped && c.Original == address) { hidden = true; break; }
            if(!hidden) continue;
            var plate = (FFXIVClientStructs.FFXIV.Client.UI.AddonNamePlate.NamePlateObject*)h.NamePlateObjectAddress;
            if(plate != null && plate->RootComponentNode != null) plate->RootComponentNode->AtkResNode.ToggleVisibility(false);
        }
    }

    // ---- targeting a pair hidden behind their copy: the game's target circle / arrow off for the while (its own setting,
    // as Simple Tweaks' "Hide Target Circle" does it) - put back as it was once you target anyone else
    private bool? targetCircleWas;

    private unsafe void UpdateTargetCircle() {
        var address = Targets.Target?.Address ?? 0;
        var hiddenTarget = false;
        if(address != 0) foreach(var c in npcClones) if(c.Pair && c.Swapped && (c.Original == address || c.Clone == address)) { hiddenTarget = true; break; }
        HideTargetArrow(hiddenTarget);
        try {
            if(hiddenTarget) {
                if(targetCircleWas == null) {
                    targetCircleWas = GameConfig.UiControl.GetBool("TargetCircleType");
                    if(targetCircleWas == true) GameConfig.UiControl.Set("TargetCircleType", 0u);
                }
            } else if(targetCircleWas is { } was) {
                if(was) GameConfig.UiControl.Set("TargetCircleType", 1u);
                targetCircleWas = null;
            }
        } catch(Exception) { targetCircleWas = null; }
    }

    // the arrow over your target is its own bit of the game's UI (its picture: ui/uld/targetcursor_hr1.tex) - hidden while
    // your target is a pair hidden behind their copy, shown again after
    private static readonly string[] TargetArrowNames = { "_TargetCursor", "TargetCursor", "_TargetCursorGround" };
    private bool targetArrowHidden, targetArrowSaid;

    /// <summary>Right before the game draws the arrow (after its own update, which shows it again every frame): off, while
    /// your target is a pair hidden behind their copy.</summary>
    private unsafe void TargetArrowPreDraw(Dalamud.Game.Addon.Lifecycle.AddonEvent type, Dalamud.Game.Addon.Lifecycle.AddonArgTypes.AddonArgs args) {
        if(!targetArrowHidden) return;
        var manager = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if(manager == null) return;
        var addon = manager->GetAddonByName(args.AddonName);
        if(addon != null && addon->RootNode != null) addon->RootNode->ToggleVisibility(false);
    }

    private unsafe void HideTargetArrow(bool hide) {
        if(!hide && !targetArrowHidden) return;
        var manager = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkUnitManager.Instance();
        if(manager == null) return;
        var found = new System.Collections.Generic.List<string>();
        foreach(var name in TargetArrowNames) {
            var addon = manager->GetAddonByName(name);
            if(addon == null || addon->RootNode == null) continue;
            found.Add(name);
            addon->RootNode->ToggleVisibility(!hide);
        }
        targetArrowHidden = hide;
        if(hide && !targetArrowSaid) {
            targetArrowSaid = true;
            Log.Warning($"[NPC copy] target arrow: {(found.Count == 0 ? "no UI element found by the names tried (" + string.Join(", ", TargetArrowNames) + ")" : "hiding " + string.Join(", ", found))}");
        }
    }

    /// <summary>The Customize+ profile on someone now (null: none / can't tell).</summary>
    private string? BodyScaleOf(int index) {
        try {
            var (_, id) = Interface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter").InvokeFunc((ushort)index);
            if(id is not { } profile) return null;
            var (_, json) = Interface.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId").InvokeFunc(profile);
            return json;
        } catch(Exception) { return null; }
    }

    /// <summary>The copy of this pair walking with you (0: none) - their hands, their walking data go to it.</summary>
    private nint PairCopyOf(nint original) {
        foreach(var c in npcClones) if(c.Pair && c.Swapped && c.Original == original) return c.Clone;
        return 0;
    }

    /// <summary>The real pair a copy is of (0: not a pair's copy).</summary>
    private nint PairOfCopy(nint copy) {
        foreach(var c in npcClones) if(c.Pair && c.Clone == copy) return c.Original;
        return 0;
    }
}
