using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Game.ClientState.Keys;

namespace GrabbySlappy;

// The fight: a silly minigame between pairs.
//   /slappy fight (a pair targeted) invites them; whoever's invited by someone already fighting joins that whole fight.
//   Everyone has 100 health, shown over their head. Punch, kick, heavy punch, heavy kick, a small heal and a block -
//   keys 1-5 and F (kept from the game while you fight), or the buttons of the fight bar.
//   A hit is decided by whoever THROWS it: if the other is in reach on the attacker's own screen as the swing lands,
//   it counts (and the critical hit is rolled there) - whoever's hit just takes it: their block, the stagger roll,
//   their health. Nothing is checked beyond that - it's a game.
//   At 0 you fall (the death falls: FightPose.cs / FightData.cs) and can do nothing but get up again, 5 seconds later -
//   which also ends the fight for you.
// Never in a duty, PvP or real combat.
public sealed partial class Plugin {
    private const int FightMaxHp = 100;
    private const int FightHeal = 4, FightBlock = 5;

    /// <summary>The moves: how often, how hard, how far, the chance to stagger - and how long each part of the swing takes.</summary>
    private static readonly (string Name, float Cooldown, int Damage, float Reach, float Stagger, float Wind, float Out, float Hold, float Back)[] FightMoves = {
        ("Punch", 0.3f, 4, 2.3f, 0f, 0.07f, 0.06f, 0.05f, 0.16f),
        ("Kick", 2f, 9, 2.8f, 0f, 0.14f, 0.08f, 0.08f, 0.25f),
        ("Heavy Punch", 6f, 18, 2.4f, 0.20f, 0.24f, 0.08f, 0.12f, 0.30f),
        ("Heavy Kick", 10f, 26, 3.0f, 0.25f, 0.30f, 0.10f, 0.14f, 0.35f),
    };
    private const float FightHealCooldown = 30f, FightCritChance = 0.15f, FightCritTimes = 1.5f, FightBlockTimes = 0.4f, FightStaggerTime = 2f;
    private const int FightHealBy = 20;
    private const double FightReviveWait = 5, FightUpTime = 0.9;

    /// <summary>A fighter as drawn here - you, or a pair as they tell it.</summary>
    private sealed class FightSide {
        public bool In;
        public int Hp = FightMaxHp;
        public readonly HashSet<string> Members = new();   // (theirs: who they say they fight)
        public int AttackCount = -1, AttackKind;
        public double AttackAt = -100;
        public bool Block, Stagger;
        public float BlockWeight;
        public bool Down;
        public double DownAt = -100, UpAt = -100;
        public int DownPose;
        public bool DownMirror;
        public int HitCount = -1;
        public double FlinchAt = -100;
        public float FlinchSize;
        public int InviteCount = -1;
        public int StrikeCount = -1;     // (theirs: the swings of theirs that hit someone)
        public double StruckAt = -100;
        public int ShownHits;            // (hits of yours on them shown as they landed - their own word of each isn't shown again)
        public double ShownAt = -100;
        public Vector3 Head;        // (their head, world - for the bar over it)
        public double HeadAt = -100;
    }

    private sealed class FightMember {
        public double AddedAt, SeenAt;
        public bool Confirmed;      // (they've said they fight you too)
    }

    private readonly FightSide fightMe = new();
    // (dev: your test copy as a sparring partner - on your screen only, nothing of it is sent)
    private readonly FightSide fightDummy = new();
    internal bool fightDummyOn;
    internal bool FightDummyHitsBack = true;
    private double fightDummyStaggerUntil, fightDummyNextAt, fightDummyUpAt;
    private readonly List<(int Kind, double At)> fightDummyComing = new();
    private const string FightDummyUid = "\u0001copy";
    private bool fightOn;
    private readonly Dictionary<string, FightMember> fightGroup = new();   // by their character's hash
    private readonly Dictionary<string, double> fightInvited = new();      // whom you asked, when
    private readonly Dictionary<string, double> fightGone = new();         // who left, when
    private int fightInviteCount = (int)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond % 1000000);
    private string fightInviteTo = string.Empty;
    private double fightInviteAt = -100;
    private int fightAttackCount, fightHitCount, fightLastHit, fightLastHitFlags;
    private double fightStaggerUntil, fightBusyUntil, fightReviveAt, fightLeaveAt = -1;
    private readonly double[] fightReadyAt = new double[5];
    private readonly List<(string Uid, int Kind, double At, bool Reached)> fightComing = new();
    // your own swing on its way (lands when it's thrown), and what it hit: sent, so whoever was hit takes it
    private int fightSwingKind = -1;
    private double fightSwingLandsAt;
    private int fightStrikeCount, fightStrikeKind;
    private bool fightStrikeCrit;
    private readonly List<string> fightStrikeOn = new();
    private readonly Dictionary<string, RemotePlayer> fightByIdent = new();
    private string fightAsking = string.Empty;
    private double fightAskedAt;
    private readonly Dictionary<string, DateTime> fightDenied = new();
    private readonly List<(nint Actor, string Text, uint Colour, double At, float Size)> fightNumbers = new();

    // (the keys: 1-5 and F - read by the window's own state, so one kept from the game still reads as held)
    private static readonly VirtualKey[] FightKeys = { VirtualKey.KEY_1, VirtualKey.KEY_2, VirtualKey.KEY_3, VirtualKey.KEY_4, VirtualKey.KEY_5, VirtualKey.F };
    private static readonly string[] FightKeyNames = { "1", "2", "3", "4", "5", "F" };
    private static readonly VirtualKey[] FightMoveKeys = {
        VirtualKey.W, VirtualKey.A, VirtualKey.S, VirtualKey.D, VirtualKey.Q, VirtualKey.E, VirtualKey.SPACE,
        VirtualKey.UP, VirtualKey.DOWN, VirtualKey.LEFT, VirtualKey.RIGHT,
    };
    private readonly bool[] fightKeyWas = new bool[6], fightKeyPressed = new bool[6];
    private bool fightBlockKey, fightBlockButton;

    private bool FightActive => fightOn || fightMe.Down || fightLeaveAt >= 0;
    private bool FightCantAct => fightMe.Down || fightLeaveAt >= 0 || clock.Elapsed.TotalSeconds < fightStaggerUntil;

    /// <summary>Every game tick, before the game reads its keys: the fight's keys read - and kept from the game (your
    /// hotbars don't fire); knocked down or staggered, the movement keys too.</summary>
    private void FightKeysTick() {
        if(!FightActive) { fightBlockKey = false; Array.Clear(fightKeyWas); return; }
        if(typingNow || !GameInFront()) { fightBlockKey = false; return; }
        try {
            for(var i = 0; i < FightKeys.Length; i++) {
                var down = (GetAsyncKeyState((int)FightKeys[i]) & 0x8000) != 0;
                if(down && !fightKeyWas[i]) fightKeyPressed[i] = true;
                fightKeyWas[i] = down;
                if(i == FightBlock) fightBlockKey = down;
                if(Keys.IsVirtualKeyValid(FightKeys[i]) && Keys[FightKeys[i]]) Keys[FightKeys[i]] = false;
            }
            if(FightCantAct)
                foreach(var key in FightMoveKeys)
                    if(Keys.IsVirtualKeyValid(key) && Keys[key]) Keys[key] = false;
        } catch(Exception ex) {
            Log.Warning($"[fight] keys: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- starting, leaving

    /// <summary>/slappy fight: your target (a pair) is invited - into the fight you're in, if you're in one.
    /// /slappy fight leave: out of it.</summary>
    internal void FightCommand(string arg) {
        if(arg.Equals("leave", StringComparison.OrdinalIgnoreCase) || arg.Equals("stop", StringComparison.OrdinalIgnoreCase)) {
            if(fightMe.Down) { Chat.Print("[Slappy & Grabby] you're knocked out - get up first."); return; }
            if(fightOn) FightEnd("you left the fight."); else Chat.Print("[Slappy & Grabby] you aren't in a fight.");
            return;
        }
        if(Objects.LocalPlayer is not { } self) return;
        if(NoFollowHere || Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat] || Client.IsGPosing) {
            Chat.Print("[Slappy & Grabby] no fights in a duty, PvP, combat or GPose.");
            return;
        }
        if(fightMe.Down || fightLeaveAt >= 0) { Chat.Print("[Slappy & Grabby] you're knocked out - get up first."); return; }
        // (dev: your test copy - targeted, or there with nobody else targeted)
        if(testClone != 0 && IsDev() && (Targets.Target is not { } aimed || aimed.Address == testClone || aimed.Address == self.Address)) { FightDummyStart(); return; }
        if(Targets.Target is not { } target || target.Address == self.Address) { Chat.Print("[Slappy & Grabby] target the pair to fight first."); return; }
        var who = PairOfCopy(target.Address) is var real and not 0 ? real : target.Address;
        if(IdentOf(who) is not { Length: > 0 } ident) { Chat.Print("[Slappy & Grabby] that isn't a player - only your pairs can be invited to a fight."); return; }
        if(RemoteFor(who) is null) {
            // (nothing heard from them yet: still a pair if sync says they're here with you - else say what's missing)
            if(PairUidHere(ident, out var why) is not { } uid) { Chat.Print($"[Slappy & Grabby] can't invite {NameOf(who)}: {why}"); return; }
            if(!remotes.ContainsKey(uid)) remotes[uid] = new RemotePlayer { Uid = uid };
        }
        if(fightGroup.ContainsKey(ident)) { Chat.Print($"[Slappy & Grabby] {NameOf(who)} is in your fight already."); return; }
        if(fightGroup.Count >= 7) { Chat.Print("[Slappy & Grabby] the fight is full."); return; }
        var now = clock.Elapsed.TotalSeconds;
        if(!fightOn) FightStart();
        fightInvited[ident] = now;
        fightInviteCount++;
        fightInviteTo = ident;
        fightInviteAt = now;
        Chat.Print($"[Slappy & Grabby] invited {NameOf(who)} to {(fightGroup.Count > 0 ? "the" : "a")} fight.");
    }

    /// <summary>The sync code of the pair playing this character (by its hash), if sync has them here with you -
    /// else why not, in words for the chat.</summary>
    private string? PairUidHere(string ident, out string why) {
        why = string.Empty;
        if(!config.SyncEnabled || sync == null || syncUid.Length == 0) { why = "you aren't connected to sync (the settings' Sync section)."; return null; }
        var online = 0;
        foreach(var (uid, peer) in syncPeers) {
            if(!peer.Online) continue;
            online++;
            if(peer.Ident == ident) return uid;
        }
        why = online == 0
            ? "none of your pairs is online with you here. Both of you need the other's code added (or auto-pair on both sides), sync connected, and to be in the same place."
            : "sync has pairs of yours here, but not on this character. They may not have added your code, be paused, or have only just arrived - give it a few seconds.";
        return null;
    }

    private void FightStart() {
        fightOn = true;
        fightMe.In = true;
        fightMe.Hp = FightMaxHp;
        fightMe.Block = false;
        fightMe.AttackAt = fightMe.FlinchAt = -100;
        fightStaggerUntil = fightBusyUntil = 0;
        fightLeaveAt = -1;
        Array.Clear(fightReadyAt);
        fightComing.Clear();
        fightSwingKind = -1;
        fightStrikeOn.Clear();
        Array.Clear(fightKeyPressed);
    }

    private void FightEnd(string why) {
        if(!fightOn && fightLeaveAt < 0) return;
        fightOn = false;
        fightMe.In = false;
        fightMe.Block = false;
        fightMe.Hp = FightMaxHp;
        fightLeaveAt = -1;
        fightGroup.Clear();
        fightInvited.Clear();
        fightGone.Clear();
        fightInviteTo = string.Empty;
        fightComing.Clear();
        fightStaggerUntil = 0;
        fightDummyOn = false;
        fightDummy.In = fightDummy.Block = fightDummy.Stagger = false;
        if(fightDummy.Down) { fightDummy.Down = false; fightDummy.UpAt = clock.Elapsed.TotalSeconds; }
        fightDummyComing.Clear();
        if(why.Length > 0) Chat.Print($"[Slappy & Grabby] {why}");
    }

    /// <summary>(Dev) A fight with your test copy: it takes your hits as a pair would, and (if set) swings back.</summary>
    internal void FightDummyStart() {
        if(testClone == 0) { Chat.Print("[Slappy & Grabby] make the test copy first (the dev window)."); return; }
        if(fightMe.Down || fightLeaveAt >= 0) return;
        if(!fightOn) FightStart();
        var now = clock.Elapsed.TotalSeconds;
        fightDummyOn = true;
        fightDummy.In = true;
        fightDummy.Hp = FightMaxHp;
        fightDummy.Down = fightDummy.Block = fightDummy.Stagger = false;
        fightDummy.AttackAt = fightDummy.FlinchAt = fightDummy.UpAt = -100;
        fightDummy.AttackCount = 0;
        fightDummyStaggerUntil = 0;
        fightDummyNextAt = now + 2;
        fightDummyComing.Clear();
        Chat.Print("[Slappy & Grabby] fighting your test copy - keys 1-5 and F, or the fight bar. /slappy fight leave ends it.");
    }

    private void UpdateFightDummy(double now, nint self) {
        if(!fightDummyOn) return;
        if(testClone == 0) { fightDummyOn = false; fightDummy.In = false; return; }
        var d = fightDummy;
        d.Stagger = now < fightDummyStaggerUntil;
        // your swings getting there
        for(var i = fightDummyComing.Count - 1; i >= 0; i--) {
            var (kind, at) = fightDummyComing[i];
            if(now < at) continue;
            fightDummyComing.RemoveAt(i);
            if(d.Down || !FightReaches(self, testClone, FightMoves[kind].Reach, true)) continue;
            var move = FightMoves[kind];
            var crit = random.NextDouble() < FightCritChance;
            var blocked = d.Block;
            float damage = move.Damage;
            if(crit) damage *= FightCritTimes;
            if(blocked) damage *= FightBlockTimes;
            var taken = Math.Max(1, (int)MathF.Round(damage));
            d.Hp = Math.Max(0, d.Hp - taken);
            d.FlinchAt = now;
            d.FlinchSize = blocked ? 0.35f : kind >= 2 ? 1.8f : 1f;
            FightHitShown(testClone, taken, crit, blocked, now);
            if(d.Hp <= 0) {
                d.Down = true;
                d.DownAt = now;
                d.DownPose = random.Next(FightData.Deaths.Length);
                d.DownMirror = random.Next(2) == 0;
                d.Block = false;
                fightDummyUpAt = now + 7;
                Chat.Print("[Slappy & Grabby] your copy is knocked out! (It gets up again in a moment.)");
            } else if(!blocked && move.Stagger > 0 && random.NextDouble() < move.Stagger) {
                fightDummyStaggerUntil = now + FightStaggerTime;
                FightNumber(testClone, "Staggered!", 0xFF40C0FF, now + 0.15, 1f);
            }
        }
        // down: up again by itself, fresh
        if(d.Down) {
            if(now >= fightDummyUpAt) { d.Down = false; d.UpAt = now; d.Hp = FightMaxHp; fightDummyNextAt = now + 2.5; }
            return;
        }
        if(!FightDummyHitsBack || d.Stagger || fightMe.Down || fightLeaveAt >= 0) { d.Block = false; return; }
        // it swings back now and then - and blocks for a moment in between
        if(now >= fightDummyNextAt) {
            var roll = random.NextDouble();
            if(roll < 0.2) { d.Block = true; fightDummyNextAt = now + 1.2; return; }
            d.Block = false;
            var kind = roll < 0.6 ? 0 : roll < 0.8 ? 1 : roll < 0.9 ? 2 : 3;
            d.AttackKind = kind;
            d.AttackAt = now;
            d.AttackCount++;
            if(fightComing.Count < 16) fightComing.Add((FightDummyUid, kind, now + FightMoves[kind].Wind + FightMoves[kind].Out, false));
            fightDummyNextAt = now + 0.9 + random.NextDouble() * 1.6;
        }
    }

    private void FightAdd(string ident, double now) {
        if(ident.Length == 0 || ident.Length > 96 || fightGroup.ContainsKey(ident) || fightGroup.Count >= 7 || ident == MyIdent()) return;
        if(fightGone.TryGetValue(ident, out var went) && now - went < 30) return;   // (just left: not pulled back in by who still lists them)
        fightGroup[ident] = new FightMember { AddedAt = now, SeenAt = now };
    }

    // ---------------------------------------------------------------- every frame

    private void UpdateFight() {
        var now = clock.Elapsed.TotalSeconds;
        var self = Objects.LocalPlayer;
        if(fightOn && (self == null || NoFollowHere || Client.IsGPosing || Conditions[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat])) {
            // (knocked out there: up at once - nothing of the fight goes on in a duty)
            fightMe.Down = false;
            FightEnd("the fight's over - not in a duty, PvP, combat or GPose.");
        }
        if(self == null) { fightAsking = string.Empty; return; }
        var mine = MyIdent();

        // who's who (their character's hash -> the pair)
        fightByIdent.Clear();
        var anyFighting = FightActive || fightAsking.Length > 0;
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0) continue;
            if(!anyFighting && !remote.Fight.In) continue;
            if(IdentOf(remote.Owner) is { Length: > 0 } ident) fightByIdent[ident] = remote;
        }

        if(fightOn) {
            // whoever you invited and says they fight you: in. Whoever someone in your fight fights: in too (the group).
            foreach(var (ident, remote) in fightByIdent) {
                if(!remote.Fight.In || !remote.Fight.Members.Contains(mine)) continue;
                if(fightInvited.ContainsKey(ident)) { fightInvited.Remove(ident); fightGone.Remove(ident); FightAdd(ident, now); }
            }
            var more = new List<string>();
            foreach(var (ident, member) in fightGroup) {
                if(!fightByIdent.TryGetValue(ident, out var remote) || !remote.Fight.In) continue;
                if(remote.Fight.Members.Contains(mine)) { member.Confirmed = true; member.SeenAt = now; }
                if(member.Confirmed) foreach(var other in remote.Fight.Members) if(other != mine && !fightGroup.ContainsKey(other)) more.Add(other);
            }
            foreach(var other in more) FightAdd(other, now);
            // gone: said so (or went) a few seconds ago - or never joined
            var gone = new List<string>();
            foreach(var (ident, member) in fightGroup)
                if(member.Confirmed ? now - member.SeenAt > 3 : now - member.AddedAt > 20) gone.Add(ident);
            foreach(var ident in gone) {
                var joined = fightGroup[ident].Confirmed;
                fightGroup.Remove(ident);
                fightGone[ident] = now;
                if(joined && fightByIdent.TryGetValue(ident, out var left) && left.Owner != 0) Chat.Print($"[Slappy & Grabby] {NameOf(left.Owner)} left the fight.");
            }
            // everyone else knocked out: over at once - you won (they still have to get up themselves)
            if(!fightMe.Down && fightLeaveAt < 0 && fightGroup.Count > 0) {
                int joined = 0, standing = 0;
                foreach(var (ident, member) in fightGroup) {
                    if(!member.Confirmed) continue;
                    joined++;
                    if(!fightByIdent.TryGetValue(ident, out var remote) || !remote.Fight.In || !remote.Fight.Down) standing++;
                }
                if(joined > 0 && standing == 0) { FightEnd("you won the fight - everyone else is knocked out!"); }
            }
            var waiting = false;
            foreach(var at in fightInvited.Values) if(now - at < 30) waiting = true;
            if(!waiting) fightInvited.Clear();
            if(fightGroup.Count == 0 && !waiting && !fightMe.Down && fightLeaveAt < 0 && !fightDummyOn) FightEnd("the fight's over - nobody's left in it.");
        }

        // your keys and the bar's buttons
        for(var i = 0; i < 5; i++) if(fightKeyPressed[i]) { fightKeyPressed[i] = false; FightUse(i); }
        fightKeyPressed[FightBlock] = false;
        fightMe.Block = fightOn && !FightCantAct && (fightBlockKey || fightBlockButton) && now >= fightBusyUntil;
        fightMe.Stagger = now < fightStaggerUntil;

        // your swing lands: whoever of the fight is in reach ON YOUR SCREEN is hit - you decide, they take it
        if(fightSwingKind >= 0 && now >= fightSwingLandsAt) {
            var kind = fightSwingKind;
            fightSwingKind = -1;
            if(fightOn && !fightMe.Down && fightLeaveAt < 0) {
                var crit = random.NextDouble() < FightCritChance;
                var hit = new List<string>();
                foreach(var (ident, remote) in fightByIdent) {
                    if(!fightGroup.ContainsKey(ident) || !remote.Fight.In || remote.Fight.Down || hit.Count >= 7) continue;
                    if(!FightReaches(self.Address, remote.Owner, FightMoves[kind].Reach, false)) continue;
                    hit.Add(ident);
                    // shown at once, as it will count for them (their block as seen here) - their own word of it isn't shown again
                    var blocked = remote.Fight.Block;
                    var damage = FightMoves[kind].Damage * (crit ? FightCritTimes : 1f) * (blocked ? FightBlockTimes : 1f);
                    remote.Fight.FlinchAt = now;
                    remote.Fight.FlinchSize = blocked ? 0.35f : kind >= 2 ? 1.8f : 1f;
                    remote.Fight.ShownHits++;
                    remote.Fight.ShownAt = now;
                    FightHitShown(remote.Owner, Math.Max(1, (int)MathF.Round(damage)), crit, blocked, now);
                }
                if(hit.Count > 0) {
                    fightStrikeCount++;
                    fightStrikeKind = kind;
                    fightStrikeCrit = crit;
                    fightStrikeOn.Clear();
                    fightStrikeOn.AddRange(hit);
                }
            }
        }

        // (dev) the copy's swings at you: landed (or not) when they get there
        for(var i = fightComing.Count - 1; i >= 0; i--) {
            var (uid, kind, at, _) = fightComing[i];
            if(now < at) continue;
            fightComing.RemoveAt(i);
            if(!fightOn || fightMe.Down || fightLeaveAt >= 0) continue;
            if(uid == FightDummyUid) {
                // (the copy doesn't turn to you: its reach alone)
                if(fightDummyOn && testClone != 0 && FightReaches(testClone, self.Address, FightMoves[kind].Reach, false)) FightTakeHit(kind, now, random.NextDouble() < FightCritChance);
                continue;
            }
        }

        UpdateFightDummy(now, self.Address);

        // up again: the fight's over for you
        if(fightLeaveAt >= 0 && now >= fightLeaveAt) FightEnd("you're back on your feet - the fight's over for you.");

        UpdateFightAsk(now);
        if(fightNumbers.Count > 0) fightNumbers.RemoveAll(n => now - n.At > 1.1);
        DrawFight(now);
    }

    /// <summary>Close enough, and the attacker roughly facing whoever's hit.</summary>
    private static bool FightReaches(nint attacker, nint victim, float reach, bool mustFace) {
        if(!Root(attacker, out var from, out var turn, out var size) || !Root(victim, out var to, out _, out _)) return false;
        var facing = Vector3.Transform(Vector3.UnitZ, turn);
        return FightReachesFrom(from, facing, to, reach * Math.Clamp(size.Y, 0.8f, 1.6f), mustFace);
    }

    /// <summary>The same from a spot: within reach - whichever way the attacker faces.</summary>
    private static bool FightReachesFrom(Vector3 from, Vector3 facing, Vector3 to, float reach, bool mustFace) {
        var gap = to - from;
        if(!float.IsFinite(gap.X) || !float.IsFinite(gap.Y) || !float.IsFinite(gap.Z)) return false;
        if(MathF.Abs(gap.Y) > 3f) return false;
        gap.Y = 0;
        var far = gap.Length();
        if(far > reach) return false;
        return true;   // (which way the attacker faces doesn't matter: distance alone)
    }

    /// <summary>A move of yours (0-3: the attacks, 4: the heal).</summary>
    private void FightUse(int which) {
        var now = clock.Elapsed.TotalSeconds;
        if(!fightOn || FightCantAct || which is < 0 or > 4 || now < fightReadyAt[which]) return;
        if(which == FightHeal) {
            fightReadyAt[which] = now + FightHealCooldown;
            var by = Math.Min(FightHealBy, FightMaxHp - fightMe.Hp);
            fightMe.Hp += by;
            fightHitCount++;
            fightLastHit = -by;
            fightLastHitFlags = 0;
            if(Objects.LocalPlayer is { } me) FightNumber(me.Address, $"+{by}", 0xFF60E060, now, 1.2f);
            return;
        }
        if(fightMe.Block || now < fightBusyUntil || (fightGroup.Count == 0 && !fightDummyOn)) return;
        var move = FightMoves[which];
        fightReadyAt[which] = now + move.Cooldown;
        fightBusyUntil = now + move.Wind + move.Out;
        fightAttackCount++;
        fightMe.AttackKind = which;
        fightMe.AttackAt = now;
        fightMe.AttackCount = fightAttackCount;
        fightSwingKind = which;
        fightSwingLandsAt = now + move.Wind + move.Out;
        if(fightDummyOn && fightDummyComing.Count < 16) fightDummyComing.Add((which, now + move.Wind + move.Out));
    }

    private void FightTakeHit(int kind, double now, bool crit) {
        if(Objects.LocalPlayer is not { } self) return;
        var move = FightMoves[kind];
        var blocked = fightMe.Block;
        float damage = move.Damage;
        if(crit) damage *= FightCritTimes;
        if(blocked) damage *= FightBlockTimes;
        var taken = Math.Max(1, (int)MathF.Round(damage));
        fightMe.Hp = Math.Max(0, fightMe.Hp - taken);
        fightHitCount++;
        fightLastHit = taken;
        fightLastHitFlags = (crit ? 1 : 0) | (blocked ? 2 : 0);
        fightMe.FlinchAt = now;
        fightMe.FlinchSize = blocked ? 0.35f : kind >= 2 ? 1.8f : 1f;
        FightHitShown(self.Address, taken, crit, blocked, now);
        if(fightMe.Hp <= 0) {
            fightMe.Down = true;
            fightMe.DownAt = now;
            fightMe.DownPose = random.Next(FightData.Deaths.Length);
            fightMe.DownMirror = random.Next(2) == 0;
            fightMe.Block = false;
            fightStaggerUntil = 0;
            fightReviveAt = now + FightReviveWait;
            try { EndGrab(); } catch(Exception) { }   // (nothing held on to)
            Chat.Print("[Slappy & Grabby] you're knocked out!");
            return;
        }
        if(!blocked && move.Stagger > 0 && random.NextDouble() < move.Stagger) {
            fightStaggerUntil = now + FightStaggerTime;
            FightNumber(self.Address, "Staggered!", 0xFF40C0FF, now + 0.15, 1f);
        }
    }

    /// <summary>A hit landing on someone, as seen here: the number over them and the smack.</summary>
    private void FightHitShown(nint actor, int taken, bool crit, bool blocked, double now) {
        FightNumber(actor, crit ? $"{taken}!" : taken.ToString(), blocked ? 0xFFB0B0B0 : crit ? 0xFF30D8FF : 0xFFFFFFFF, now, crit ? 1.5f : 1.1f);
        try {
            if(SlapTakes() > 0 && Root(actor, out var at, out _, out _)) PlaySoundOf("slap", SlapTakes(), at + Vector3.UnitY, blocked ? 0.35f : crit ? 1f : 0.7f);
        } catch(Exception) { }
    }

    private void FightNumber(nint actor, string text, uint colour, double at, float size) {
        if(fightNumbers.Count > 40) fightNumbers.RemoveAt(0);
        fightNumbers.Add((actor, text, colour, at, size));
    }

    /// <summary>You get up (the knocked-out prompt's button): up off the floor - and out of the fight.</summary>
    private void FightRevive() {
        var now = clock.Elapsed.TotalSeconds;
        if(!fightMe.Down || now < fightReviveAt) return;
        fightMe.Down = false;
        fightMe.UpAt = now;
        fightLeaveAt = now + FightUpTime;
    }

    // ---------------------------------------------------------------- sync

    private string FightState() {
        if(!FightActive) return string.Empty;
        var now = clock.Elapsed.TotalSeconds;
        var text = new StringBuilder(",\"fg\":{\"hp\":").Append(fightMe.Hp).Append(",\"m\":[");
        var first = true;
        foreach(var ident in fightGroup.Keys) { if(!first) text.Append(','); first = false; text.Append('"').Append(ident).Append('"'); }
        // (whoever you've just asked counts as in it for them: they see your bar and your swings once they accept)
        foreach(var ident in fightInvited.Keys) { if(!first) text.Append(','); first = false; text.Append('"').Append(ident).Append('"'); }
        text.Append("],\"a\":[").Append(fightAttackCount).Append(',').Append(fightMe.AttackKind).Append(']');
        if(fightStrikeCount > 0 && fightStrikeOn.Count > 0) {
            text.Append(",\"x\":[").Append(fightStrikeCount).Append(',').Append(fightStrikeKind).Append(',').Append(fightStrikeCrit ? 1 : 0);
            foreach(var ident in fightStrikeOn) text.Append(",\"").Append(ident).Append('"');
            text.Append(']');
        }
        if(fightMe.Block) text.Append(",\"b\":1");
        if(now < fightStaggerUntil) text.Append(",\"s\":1");
        var down = fightMe.Down ? 1 : fightLeaveAt >= 0 ? 2 : 0;
        if(down != 0) text.Append(",\"d\":[").Append(down).Append(',').Append(fightMe.DownPose).Append(',').Append(fightMe.DownMirror ? 1 : 0).Append(']');
        text.Append(",\"h\":[").Append(fightHitCount).Append(',').Append(fightLastHit).Append(',').Append(fightLastHitFlags).Append(']');
        if(fightInviteTo.Length > 0 && now - fightInviteAt < 20) text.Append(",\"i\":[").Append(fightInviteCount).Append(",\"").Append(fightInviteTo).Append("\"]");
        return text.Append('}').ToString();
    }

    /// <summary>(A pair's state:) their side of a fight.</summary>
    private void ReceiveFight(RemotePlayer remote, JsonElement d) {
        var f = remote.Fight;
        var now = clock.Elapsed.TotalSeconds;
        if(!d.TryGetProperty("fg", out var g) || g.ValueKind != JsonValueKind.Object) {
            if(f.Down) { f.Down = false; f.UpAt = now; }
            f.In = f.Block = f.Stagger = false;
            f.Members.Clear();
            f.AttackCount = f.HitCount = f.StrikeCount = -1;
            f.ShownHits = 0;
            return;
        }
        f.In = true;
        f.Hp = Math.Clamp(Int(g, "hp", FightMaxHp), 0, FightMaxHp);
        f.Members.Clear();
        if(g.TryGetProperty("m", out var m) && m.ValueKind == JsonValueKind.Array)
            foreach(var one in m.EnumerateArray())
                if(one.ValueKind == JsonValueKind.String && one.GetString() is { Length: > 0 and <= 96 } ident && f.Members.Count < 8) f.Members.Add(ident);
        f.Block = Int(g, "b", 0) == 1;
        f.Stagger = Int(g, "s", 0) == 1;
        var mine = MyIdent();
        var inMine = fightOn && remote.Owner != 0 && IdentOf(remote.Owner) is { Length: > 0 } theirs && fightGroup.ContainsKey(theirs);

        // a swing (the first heard: only remembered)
        if(g.TryGetProperty("a", out var a) && a.ValueKind == JsonValueKind.Array && a.GetArrayLength() >= 2 &&
           a[0].ValueKind == JsonValueKind.Number && a[0].TryGetInt32(out var swings) && a[1].ValueKind == JsonValueKind.Number && a[1].TryGetInt32(out var kind)) {
            if(f.AttackCount >= 0 && swings > f.AttackCount && kind >= 0 && kind < FightMoves.Length && now - f.AttackAt > 0.05) {
                f.AttackKind = kind;
                f.AttackAt = now;
            }
            f.AttackCount = swings;
        }
        // what a swing of theirs hit, as THEY saw it (the first heard: only remembered) - you among them: you take it
        if(g.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Array && x.GetArrayLength() >= 4 && x.GetArrayLength() <= 11 &&
           x[0].ValueKind == JsonValueKind.Number && x[0].TryGetInt32(out var strikes) && x[1].ValueKind == JsonValueKind.Number && x[1].TryGetInt32(out var struck) &&
           x[2].ValueKind == JsonValueKind.Number && x[2].TryGetInt32(out var strikeCrit)) {
            if(f.StrikeCount >= 0 && strikes > f.StrikeCount && struck >= 0 && struck < FightMoves.Length && inMine && !fightMe.Down && fightLeaveAt < 0 &&
               now - f.StruckAt > 0.15) {
                for(var i = 3; i < x.GetArrayLength(); i++)
                    if(x[i].ValueKind == JsonValueKind.String && x[i].GetString() == mine) { f.StruckAt = now; FightTakeHit(struck, now, strikeCrit == 1); break; }
            }
            f.StrikeCount = strikes;
        } else if(f.StrikeCount < 0) f.StrikeCount = 0;
        // knocked out / getting up
        var downState = 0;
        if(g.TryGetProperty("d", out var dn) && dn.ValueKind == JsonValueKind.Array && dn.GetArrayLength() == 3 &&
           dn[0].TryGetInt32(out var ds) && dn[1].TryGetInt32(out var dp) && dn[2].TryGetInt32(out var dm)) {
            downState = ds;
            if(ds == 1 && !f.Down) {
                f.DownPose = Math.Clamp(dp, 0, FightData.Deaths.Length - 1);
                f.DownMirror = dm == 1;
                f.DownAt = f.HitCount < 0 ? now - 10 : now;   // (already down when you met: lying there, not falling again)
                f.Down = true;
                if(inMine && f.HitCount >= 0 && remote.Owner != 0) Chat.Print($"[Slappy & Grabby] {NameOf(remote.Owner)} is knocked out!");
            }
        }
        if(downState != 1 && f.Down) { f.Down = false; f.UpAt = now; }
        // a hit they took (or a heal): the number over them
        if(g.TryGetProperty("h", out var h) && h.ValueKind == JsonValueKind.Array && h.GetArrayLength() == 3 &&
           h[0].TryGetInt32(out var hits) && h[1].TryGetInt32(out var taken) && h[2].TryGetInt32(out var flags)) {
            if(f.HitCount >= 0 && hits > f.HitCount && remote.Owner != 0 && (inMine || fightOn)) {
                taken = Math.Clamp(taken, -FightMaxHp, FightMaxHp);
                if(taken < 0) FightNumber(remote.Owner, $"+{-taken}", 0xFF60E060, now, 1.2f);
                else if(taken > 0 && f.ShownHits > 0 && now - f.ShownAt < 2) f.ShownHits--;   // (your own hit: shown as it landed)
                else if(taken > 0) {
                    f.ShownHits = 0;
                    f.FlinchAt = now;
                    f.FlinchSize = (flags & 2) != 0 ? 0.35f : taken >= 15 ? 1.8f : 1f;
                    FightHitShown(remote.Owner, taken, (flags & 1) != 0, (flags & 2) != 0, now);
                }
            }
            f.HitCount = hits;
        }
        // an invite - for you, a new one: you're asked
        if(g.TryGetProperty("i", out var inv) && inv.ValueKind == JsonValueKind.Array && inv.GetArrayLength() == 2 &&
           inv[0].TryGetInt32(out var invites) && inv[1].ValueKind == JsonValueKind.String) {
            var to = inv[1].GetString() ?? string.Empty;
            if(invites != f.InviteCount && to.Length > 0 && to == mine && !inMine && !fightMe.Down && fightLeaveAt < 0 &&
               !(fightDenied.TryGetValue(remote.Uid, out var until) && until > DateTime.UtcNow) &&
               !NoFollowHere && !Client.IsGPosing && fightAsking.Length == 0) {
                fightAsking = remote.Uid;
                fightAskedAt = now;
            }
            f.InviteCount = invites;
        }
    }
}
