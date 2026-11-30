using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.Ballistics;
using EFT.Communications;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SPT.Common.Http;
using UnityEngine;

namespace PBT.Client.Cheaters;

[Flags]
internal enum Cheat
{
    None = 0,
    Aimbot = 1,
    Godmode = 2,
    Speedhack = 4,
    Spinbot = 8,
    BunnyHop = 16,
    FightTeleport = 32,
    Fly = 64,
    Vacuum = 128,
    Stalker = 256,
    VoiceSpam = 512,
    Esp = 1024,
    All = 2047,
}

// What a cheater is after. It decides which cheats the cheater can roll and how it plays.
internal enum CheaterType
{
    Random,
    Closet,
    Looter,
    Hunter,
    Rage,
    Troll,
}

// How a cheater type aims. Turn speed in degrees a second, reaction in seconds, the cone (degrees) its aimbot snaps within,
// then per-shot hit and headshot chances, trigger hold and pause in seconds, and the rest it takes after a kill.
internal readonly record struct AimProfile(
    float Turn,
    float ReactMin,
    float ReactMax,
    float Snap,
    float Hit,
    float Head,
    float BurstMin,
    float BurstMax,
    float PauseMin,
    float PauseMax,
    float RestMin,
    float RestMax
);

// How a cheater type hunts: how far its ESP hunts, kills it goes looking for in a raid, seconds it roams between hunts,
// chance a scav is worth chasing, and seconds without getting anywhere before it gives up on a target.
internal readonly record struct HuntProfile(
    float Range,
    int KillsMin,
    int KillsMax,
    float GapMin,
    float GapMax,
    float Scavs,
    float GiveUp
);

internal sealed record Rolled(CheaterType Type, Cheat Cheats, float Accuracy, float Reaction, float Speed);

// Which bots in this raid are cheaters, their type and the cheats they rolled. The movement itself lives in CheaterBrain, which needs BigBrain.
internal static class CheaterRoster
{
    // Closet cheaters aim about as fast as a good player and miss plenty. Rage cheaters snap hard but still have to turn and react.
    private static readonly Dictionary<CheaterType, AimProfile> Profiles = new()
    {
        [CheaterType.Closet] = new(300, .35f, .6f, 4, .5f, .25f, .12f, .3f, .35f, .7f, 30, 60),
        [CheaterType.Looter] = new(360, .35f, .6f, 6, .55f, .3f, .15f, .35f, .3f, .6f, 30, 60),
        [CheaterType.Troll] = new(450, .3f, .5f, 10, .65f, .4f, .2f, .45f, .25f, .5f, 15, 30),
        [CheaterType.Hunter] = new(540, .25f, .45f, 12, .75f, .5f, .25f, .5f, .2f, .45f, 12, 25),
        [CheaterType.Rage] = new(900, .15f, .3f, 25, .85f, .7f, .4f, .8f, .15f, .35f, 4, 10),
    };

    // Looters never hunt. Closet cheaters only set up on someone close. Hunters go for a handful of players with long roams in between. Rage keeps going.
    private static readonly Dictionary<CheaterType, HuntProfile> Hunts = new()
    {
        [CheaterType.Closet] = new(80, 2, 4, 60, 150, .2f, 40),
        [CheaterType.Looter] = new(0, 0, 0, 0, 0, 0, 30),
        [CheaterType.Troll] = new(150, 1, 2, 90, 180, 0, 60),
        [CheaterType.Hunter] = new(400, 3, 6, 45, 120, .25f, 90),
        [CheaterType.Rage] = new(250, 8, 14, 15, 45, 1, 60),
    };

    private static ConfigEntry<bool>? debugLog;
    private static ConfigEntry<Cheat>? forced;
    private static ConfigEntry<CheaterType>? forcedType;
    private static ConfigEntry<int>? spawnedCheaters;
    private static readonly HashSet<int> accounts = new();

    // Type, cheats and aim tuning per account. The server rolls real cheaters; only debug picks are rolled here.
    private static readonly Dictionary<int, Rolled> rolled = new();
    private static readonly Dictionary<int, Rolled> fromServer = new();
    private static JObject table = new();

    // Accounts already reported, with the last state sent, and the bot so a death can be noticed.
    private static readonly Dictionary<int, (Player? Player, string State)> reported = new();
    private static string raidId = "";
    private static readonly Dictionary<int, float> nextLine = new();
    private static readonly Dictionary<int, float> nextEsp = new();

    // Suspicion per account. Blatant play builds it up and the in-raid anticheat bans on it.
    private static readonly Dictionary<int, float> heat = new();
    private static readonly Dictionary<Player, float> lastHit = new();
    private static readonly Dictionary<Player, Player> attackers = new();
    internal static float RaidStart;
    private static readonly HashSet<Player> speeders = new();
    private static readonly HashSet<Player> spinners = new();
    private static readonly HashSet<Player> driven = new();
    private static readonly Dictionary<Player, Player> aims = new();
    private static readonly List<Player> alive = new();
    private static readonly AccessTools.FieldRef<MovementContext, Player> contextPlayer = AccessTools.FieldRefAccess<
        MovementContext,
        Player
    >("_player");
    private static readonly Dictionary<Player, float> airborne = new();
    private static BotSpawner? spawner;
    private static JObject play = new();
    private static bool behaviour,
        fetching,
        refreshSoon;
    private static float nextRefresh,
        nextBanRoll;
    private static int picked;
    internal static bool BrainInstalled;

    internal static bool Behaviour => behaviour && BrainInstalled;
    internal static float TargetsYou => play.Value<float?>("TargetsYou") ?? .35f;
    internal static float Rivalry => play.Value<float?>("Rivalry") ?? .5f;

    // 1 at the default accuracy of 0.7.
    private static float Accuracy(Player player) => Mathf.Clamp01(Roll(player).Accuracy) / .7f;

    internal static float ReactionScale(Player player) => Mathf.Clamp(Roll(player).Reaction, .5f, 3f);

    internal static HuntProfile HuntOf(Player player) =>
        Hunts.TryGetValue(TypeOf(player), out var hunt) ? hunt : Hunts[CheaterType.Closet];

    internal static AimProfile AimOf(Player player) =>
        Profiles.TryGetValue(TypeOf(player), out var aim) ? aim : Profiles[CheaterType.Closet];

    private static float SpeedMultiplier(Player player) => Mathf.Clamp(Roll(player).Speed, 1, 6);

    internal static void Install(Harmony harmony, ConfigFile config)
    {
        debugLog = config.Bind(
            "Cheaters (debug)",
            "Log cheater behaviour",
            false,
            "Write what each cheater bot is doing to the BepInEx console."
        );
        forcedType = config.Bind(
            "Cheaters (debug)",
            "Force type",
            CheaterType.Random,
            "Every cheater is this type instead of one rolled from the server's shares."
        );
        forced = config.Bind(
            "Cheaters (debug)",
            "Force cheat",
            Cheat.None,
            "Every cheater gets this cheat on top of what it rolled, whatever its type. All gives every cheat. The chances themselves are on the server's Cheaters page."
        );
        spawnedCheaters = config.Bind(
            "Cheaters (debug)",
            "First spawned PMCs that cheat",
            0,
            new ConfigDescription(
                "Turns this many of the first PBT PMCs that actually spawn into cheaters, so you meet one quickly. They keep their normal kit. 0 is off.",
                new AcceptableValueRange<int>(0, 10)
            )
        );

        BrainExclusions.Install(harmony);
        OrbitCompat.Install(harmony);

        var damage = AccessTools.Method(typeof(Player), nameof(Player.ApplyDamageInfo));
        if (damage is null)
            Plugin.Report("Cheater godmode unavailable.");
        else
            harmony.Patch(damage, prefix: new HarmonyMethod(typeof(CheaterRoster), nameof(Damage)));

        var shot = AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.InitiateShot));
        if (shot is null)
            Plugin.Report("Cheater aimbot unavailable.");
        else
            harmony.Patch(shot, prefix: new HarmonyMethod(typeof(CheaterRoster), nameof(Aimbot)));

        var motion = AccessTools.Method(typeof(MovementContext), nameof(MovementContext.DirectApplyMotion));
        if (motion is null)
            Plugin.Report("Cheater speedhack unavailable.");
        else
            harmony.Patch(
                motion,
                prefix: new HarmonyMethod(typeof(CheaterRoster), nameof(Speedhack)),
                postfix: new HarmonyMethod(typeof(CheaterRoster), nameof(SpeedhackDone))
            );

        var shall = AccessTools.Method(typeof(BotReload), nameof(BotReload.FightShallReload));
        if (shall is null)
            Plugin.Report("Cheater reloads unavailable.");
        else
            harmony.Patch(shall, prefix: new HarmonyMethod(typeof(CheaterRoster), nameof(ShallReload)));

        var preActivate = AccessTools.Method(typeof(BotOwner), nameof(BotOwner.PreActivate));
        if (preActivate is null)
            Plugin.Report("Cheater spawn check unavailable, SAIN may take late cheaters.");
        else
            harmony.Patch(preActivate, prefix: new HarmonyMethod(typeof(CheaterRoster), nameof(PreActivate)));

        var steer = AccessTools.Method(typeof(BotSteering), nameof(BotSteering.ManualFixedUpdate));
        if (steer is null)
            Plugin.Report("Cheater spinbot movement fix unavailable.");
        else
            harmony.Patch(steer, postfix: new HarmonyMethod(typeof(CheaterRoster), nameof(SpinMove)));
    }

    // BotOwner runs the mover before steering, so a spinner's walk input is relative to where it faced a moment ago
    // and every spin step or flick sends it off its path. Redone after the turn, against the facing it really has.
    private static void SpinMove(BotSteering __instance)
    {
        if (spinners.Count == 0 || __instance._player is not { } player || !spinners.Contains(player))
            return;
        if (player.AIData?.BotOwner?.Mover is { IsMoving: true } mover)
            player.Move(mover.TurnMove());
    }

    private static readonly List<KeyValuePair<int, (Player? Player, string State)>> reportedScratch = new();

    // Destroyed bots stay reachable through these until the next raid starts, which keeps their whole object graphs alive in the menu.
    internal static void RaidEnded()
    {
        reported.Clear();
        reportedScratch.Clear();
        lastHit.Clear();
        attackers.Clear();
        shotAt.Clear();
        watched.Clear();
        speeders.Clear();
        spinners.Clear();
        driven.Clear();
        aims.Clear();
        airborne.Clear();
        alive.Clear();
        containers = null;
        CheaterMind.Clear();
    }

    internal static void RaidStarted(string raid)
    {
        raidId = raid;
        accounts.Clear();
        rolled.Clear();
        fromServer.Clear();
        reported.Clear();
        nextLine.Clear();
        nextEsp.Clear();
        heat.Clear();
        lastHit.Clear();
        attackers.Clear();
        shotAt.Clear();
        watched.Clear();
        nextRefusal.Clear();
        angered.Clear();
        extracted.Clear();
        RaidStart = Time.time;
        speeders.Clear();
        spinners.Clear();
        driven.Clear();
        aims.Clear();
        airborne.Clear();
        containers = null;
        CheaterMind.Clear();
        OrbitCompat.RaidStarted();
        if (BrainInstalled)
            BrainExclusions.RaidStarted();
        if (spawner is not null)
            spawner.OnBotCreated -= BotCreated;
        spawner = null;
        refreshSoon = false;
        nextBanRoll = 0;
        picked = 0;
        lastSpawnFetch = -10;
        // Fetched before any bot spawns, so a cheater acts like one (and ORBIT never gets it) from its first frame.
        nextRefresh = Time.unscaledTime + 20;
        try
        {
            Apply(RequestHandler.PostJson("/pbt/raid/cheaters", RosterRequest()));
        }
        catch (Exception ex)
        {
            nextRefresh = 0;
            Plugin.Report("Cheater roster unavailable: " + ex.Message);
        }

        LoadPrices();
    }

    // Client item templates carry no price, so loot is valued by the server's handbook.
    private static readonly Dictionary<string, int> prices = new();

    private static void LoadPrices()
    {
        if (prices.Count > 0)
            return;
        try
        {
            if (JObject.Parse(RequestHandler.PostJson("/pbt/raid/prices", "{}"))["Prices"] is JObject table)
                foreach (var pair in table)
                    prices[pair.Key] = (int)Math.Min(int.MaxValue, pair.Value?.Value<double>() ?? 0);
            Log($"Loaded {prices.Count} loot prices.");
        }
        catch (Exception ex)
        {
            Plugin.Report("Loot prices unavailable: " + ex.Message);
        }
    }

    private static string RosterRequest() => new JObject { ["RaidId"] = raidId }.ToString(Newtonsoft.Json.Formatting.None);

    // SAIN picks its bots in a PreActivate postfix and never lets go, which is before OnBotCreated. A PMC generated after
    // the last roster fetch (waves, debug picks) has to be known as a cheater here or SAIN keeps it for the whole raid.
    private static void PreActivate(BotOwner __instance)
    {
        try
        {
            // Raid-start PMCs can activate before GameWorld.OnGameStarted, so neither the raid id nor the SAIN patch may be waited for.
            if (__instance?.GetPlayer is not { } player)
                return;
            if (player.Side is not (EPlayerSide.Usec or EPlayerSide.Bear) || !RaidActivity.IsPbtAccount(Account(player)))
                return;
            if (BrainInstalled)
                BrainExclusions.RaidStarted();
            Consider(player);
            // One fetch covers a whole group, its profiles were all generated before the first one activates.
            if (IsCheater(player) || Time.unscaledTime - lastSpawnFetch < 2)
                return;
            lastSpawnFetch = Time.unscaledTime;
            Apply(RequestHandler.PostJson("/pbt/raid/cheaters", RosterRequest()));
        }
        catch (Exception ex)
        {
            Log("Spawn roster check failed: " + ex.Message);
        }
    }

    private static float lastSpawnFetch = -10;

    // Backstop for bots whose PreActivate check failed.
    private static void BotCreated(BotOwner owner)
    {
        try
        {
            if (owner?.GetPlayer is not { } player)
                return;
            Consider(player);
            if (IsCheater(player))
                Adopt(player);
            else if (player.Side is EPlayerSide.Usec or EPlayerSide.Bear && RaidActivity.IsPbtAccount(Account(player)))
                refreshSoon = true;
        }
        catch (Exception ex)
        {
            Log("Bot spawn check failed: " + ex.Message);
        }
    }

    // Debug picks: generated bots spawn in random order, so the server's debug cheaters may never show up. This picks from those that do.
    private static void Consider(Player player)
    {
        if (
            picked < spawnedCheaters!.Value
            && player.Side is EPlayerSide.Usec or EPlayerSide.Bear
            && RaidActivity.IsPbtAccount(Account(player))
            && accounts.Add(Account(player))
        )
        {
            picked++;
            Log($"Debug: {player.Profile.Nickname} turned cheater on spawn.");
        }
    }

    private static void Adopt(Player player)
    {
        if (!behaviour)
            return;
        if (!reported.ContainsKey(Account(player)))
            See(player, "Spawned");
    }

    // A vacuum bot leaves you be (and drops you as an enemy so its own AI does too) until you shoot it. Then it fights back for the rest of the raid.
    internal static bool Spares(Player bot, Player? p) =>
        p is not null && p.IsYourPlayer && IsCheater(bot) && Has(bot, Cheat.Vacuum) && !angered.Contains(bot);

    // Bot profiles usually have no GroupId, so a squad is only known by its BotsGroup. Faction allies are deliberately not friends.
    internal static bool IsFriendly(Player bot, Player? other)
    {
        if (other is null || other == bot || BtrGuard.IsBtr(other))
            return true;
        if (!string.IsNullOrEmpty(bot.GroupId) && other.GroupId == bot.GroupId)
            return true;
        try
        {
            var mine = bot.AIData?.BotOwner;
            var theirs = other.AIData?.BotOwner;
            return mine?.BotsGroup is { } group && group == theirs?.BotsGroup;
        }
        catch
        {
            return false;
        }
    }

    // A squadmate or ally standing within a body width of the line from the bot's head to the target.
    internal static bool FriendlyInLine(Player bot, Player target)
    {
        var from = bot.PlayerBones.Head.position;
        var line = target.PlayerBones.Head.position - from;
        float length = line.magnitude;
        if (length < .01f)
            return false;
        line /= length;
        foreach (var p in Singleton<GameWorld>.Instance.AllAlivePlayersList)
        {
            if (p == null || p == bot || p == target || p.HealthController?.IsAlive != true || !IsFriendly(bot, p))
                continue;
            var to = p.Position + Vector3.up * 1.1f - from;
            float along = Vector3.Dot(to, line);
            if (along > 0 && along < length && (to - line * along).sqrMagnitude < .9f * .9f)
                return true;
        }
        return false;
    }

    private static readonly HashSet<Player> angered = new();
    private static readonly HashSet<Player> extracted = new();

    private static void Anger(Player bot, Player me)
    {
        if (!angered.Add(bot))
            return;
        Log($"{bot.Profile.Nickname} was shot by you and drops the truce.");
        try
        {
            if (bot.AIData?.BotOwner?.BotsGroup is { } group && !group.IsEnemy(me))
                group.AddEnemy(me, EBotEnemyCause.addPlayer);
        }
        catch (Exception ex)
        {
            Log($"Truce end failed for {bot.Profile.Nickname}: {ex.Message}");
        }
    }

    private static void Truce(Player bot)
    {
        if (
            angered.Contains(bot)
            || Singleton<GameWorld>.Instance.MainPlayer is not { } me
            || bot.AIData?.BotOwner?.BotsGroup is not { } group
        )
            return;
        try
        {
            if (group.IsEnemy(me))
            {
                group.RemoveEnemy(me);
                group.AddNeutral(me);
            }
        }
        catch (Exception ex)
        {
            Log($"Truce failed for {bot.Profile.Nickname}: {ex.Message}");
        }
    }

    // Anything that leaves a cheater off the ground for seconds (a blink into the air, a bad landing) froze it in the jump state.
    private static void KeepGrounded(Player bot)
    {
        if (bot.MovementContext is not { } ctx || ctx.IsGrounded)
        {
            airborne.Remove(bot);
            return;
        }
        if (!airborne.TryGetValue(bot, out float since))
        {
            airborne[bot] = Time.time;
            return;
        }
        if (Time.time - since < 3 || bot.AIData?.BotOwner?.Mover is not { } mover)
            return;
        airborne.Remove(bot);
        var from = bot.Position + Vector3.up * .5f;
        var probe = Physics.Raycast(from, Vector3.down, out var hit, 60f, LayersMaskController.HighPolyWithTerrainMask)
            ? hit.point
            : from;
        if (!UnityEngine.AI.NavMesh.SamplePosition(probe, out var nav, 6f, UnityEngine.AI.NavMesh.AllAreas))
            return;
        mover.Teleport(nav.position);
        Log($"{bot.Profile.Nickname} was stuck in the air, put back on the ground.");
    }

    internal static void Log(string message)
    {
        if (debugLog?.Value == true)
            Plugin.Trace("[Cheater] " + message);
    }

    private static int Account(Player? player) =>
        player?.Profile?.AccountId is { } id && int.TryParse(id, out int account) ? account : 0;

    internal static bool IsCheater(Player? player) => player is not null && accounts.Contains(Account(player));

    private static Rolled Roll(Player player)
    {
        int account = Account(player);
        if (rolled.TryGetValue(account, out var known))
            return known;

        var forcedTo = forcedType?.Value ?? CheaterType.Random;
        bool local =
            !fromServer.TryGetValue(account, out var result) || forcedTo != CheaterType.Random && forcedTo != result.Type;
        if (local)
            result = RollHere(account, forcedTo == CheaterType.Random ? RollType(account) : forcedTo);
        result = Vacuumer(account, result!);
        rolled[account] = result;
        Log(
            $"{player.Profile.Nickname} is a {result!.Type} cheater with {result.Cheats}{(local ? " (rolled on the client)" : "")}."
        );
        return result;
    }

    // Debug picks and forced types only. Same rule as the server: the type's chance for each cheat.
    private static Rolled RollHere(int account, CheaterType type)
    {
        var p = table[type.ToString()] as JObject;
        var cheats = Cheat.None;
        int salt = 10;
        foreach (Cheat cheat in Enum.GetValues(typeof(Cheat)))
        {
            if (cheat is Cheat.None or Cheat.All)
                continue;
            if (Hash(account, salt++) < (p?.Value<float?>(cheat.ToString()) ?? 0))
                cheats |= cheat;
        }

        // Like the server's shared mode: a closet cheater that rolled nothing still runs one of the two.
        if (type == CheaterType.Closet && cheats == Cheat.None && play.Value<string?>("Mode") != "PerType")
            cheats = Hash(account, 30) < .5f ? Cheat.Aimbot : Cheat.Esp;

        return new Rolled(
            type,
            cheats,
            p?.Value<float?>("AimAccuracy") ?? .7f,
            p?.Value<float?>("ReactionTime") ?? 1f,
            p?.Value<float?>("SpeedMultiplier") ?? 2.2f
        );
    }

    // Vacuum bots mostly speedhack and fly between loot, and half of them cannot be killed. Fixed per account.
    private static Rolled Vacuumer(int account, Rolled r)
    {
        if ((r.Cheats & Cheat.Vacuum) == 0)
            return r;
        var cheats = r.Cheats & ~Cheat.Godmode;
        if (Hash(account, 31) < .5f)
            cheats |= Cheat.Godmode;
        if (Hash(account, 32) < .8f)
            cheats |= Cheat.Speedhack;
        if (Hash(account, 33) < .7f)
            cheats |= Cheat.Fly;
        return r with { Cheats = cheats };
    }

    private static float Weight(CheaterType type) =>
        Math.Max(0, (table[type.ToString()] as JObject)?.Value<float?>("Weight") ?? 0);

    private static CheaterType RollType(int account)
    {
        CheaterType[] types = [CheaterType.Closet, CheaterType.Looter, CheaterType.Hunter, CheaterType.Rage, CheaterType.Troll];
        float total = types.Sum(Weight);
        if (total <= 0)
            return CheaterType.Closet;
        float roll = Hash(account, 1) * total;
        foreach (var type in types)
            if ((roll -= Weight(type)) < 0)
                return type;
        return CheaterType.Closet;
    }

    internal static CheaterType TypeOf(Player player) => Roll(player).Type;

    internal static Cheat CheatsOf(Player player) => Roll(player).Cheats | (forced?.Value ?? Cheat.None);

    internal static bool Has(Player player, Cheat cheat) => (CheatsOf(player) & cheat) != 0;

    internal static float SinceHit(Player player) => lastHit.TryGetValue(player, out float t) ? Time.time - t : float.MaxValue;

    // The game refuses reloads with an enemy in view or when it would rather swap guns; a cheater's own request gets through.
    private static readonly HashSet<BotOwner> reloading = new();
    private static readonly AccessTools.FieldRef<BotData, BotOwner> dataOwner = AccessTools.FieldRefAccess<BotData, BotOwner>(
        "_owner"
    );

    private static bool ShallReload(BotReload __instance, ref bool __result)
    {
        if (reloading.Count == 0 || !reloading.Contains(dataOwner(__instance)) || __instance.Reloading)
            return true;
        __result = true;
        return false;
    }

    internal static bool Jammed(BotOwner owner) =>
        (owner.WeaponManager?.CurrentWeapon?.MalfState?.State ?? EFT.InventoryLogic.Weapon.EMalfunctionState.None)
        != EFT.InventoryLogic.Weapon.EMalfunctionState.None;

    // Clears a jam through the game's own repair steps. True while it is still at it.
    internal static bool ClearJam(BotOwner owner)
    {
        if (owner.WeaponManager?.Malfunctions is not { } jam)
            return false;
        if (!Jammed(owner))
        {
            // The game latches _malfFixed after a repair and only its own malfunction layer resets it. Left set,
            // HaveMalfunction stays true for good: no reload, no shooting, StopMove every frame.
            if (jam._malfFixed || jam._preFixed)
            {
                jam._malfFixed = jam._preFixed = jam._weaponExamined = false;
                Log($"{owner.Profile?.Nickname} cleared its jam.");
            }
            return false;
        }
        jam.Update();
        return true;
    }

    // Reloads when empty, or below about a third while not shooting. True if a reload started.
    internal static bool Reload(BotOwner owner, bool firing)
    {
        if (owner.WeaponManager?.Reload is not { } reload)
            return false;
        if (reload.Reloading)
        {
            // A reload whose callback never came keeps Reloading set. The game's own reset fires once per bot and only from
            // its brain nodes, so the gun stayed "busy" for the rest of the raid.
            if (Time.time - reload._reloadStartTime > 25)
            {
                reload.Reloading = false;
                Diag($"{owner.Profile?.Nickname} was stuck reloading for 25 s, reset.");
            }
            return false;
        }
        int count,
            max;
        try
        {
            count = reload.BulletCount;
            max = reload.MaxBulletCount;
        }
        catch
        {
            // MaxBulletCount throws with no magazine in the gun, which is exactly when it needs one.
            count = 0;
            max = 1;
        }
        if (max <= 0 || count > 0 && (firing || count > max * .35f))
            return false;
        reloading.Add(owner);
        try
        {
            bool started = reload.TryReload();
            if (!started && count == 0)
                started = ReloadFromBackpack(owner, reload);
            if (!started && count == 0)
                Refused(owner, reload, max);
            return started;
        }
        catch (Exception ex)
        {
            Log($"Reload failed for {owner.Profile?.Nickname}: {ex.Message}");
            return false;
        }
        finally
        {
            reloading.Remove(owner);
        }
    }

    private static readonly EquipmentSlot[] backpackSlot = [EquipmentSlot.Backpack];
    private static readonly List<Magazine> packed = new();

    // The game reloads box mags only from pockets and rig (Inventory.FastAccessSlots). A cheater kit with no rig, or a rig full
    // of the old gun's mags, gets its spares put in the backpack by the server, so it emptied one mag and never reloaded again.
    private static bool ReloadFromBackpack(BotOwner owner, BotReload reload)
    {
        if (
            owner.WeaponManager?.CurrentWeapon
                is not { ReloadMode: EFT.InventoryLogic.Weapon.EReloadMode.ExternalMagazine } weapon
            || weapon.GetMagazineSlot() is not { } slot
            || owner.GetPlayer?.InventoryController is not { } inventory
            || reload.ShootController?.CanStartReload() != true
        )
            return false;
        Magazine? best = null;
        packed.Clear();
        inventory.GetAcceptableItemsNonAlloc(backpackSlot, packed, mag => mag.Count > 0 && slot.CanAccept(mag));
        foreach (var mag in packed)
            if (
                (best is null || mag.Count > best.Count)
                && ItemManipulator.CheckMoveIgnoringTargetItem(mag, slot, inventory).Succeeded
            )
                best = mag;
        packed.Clear();
        if (best is null)
            return false;
        reload.Reloading = true;
        reload.ReloadMagazine(best);
        Log($"{owner.Profile?.Nickname} reloads from its backpack.");
        return true;
    }

    private static readonly Dictionary<BotOwner, float> nextRefusal = new();

    // An empty gun that will not reload, with the game's reasons, at most every 10 s per bot.
    private static void Refused(BotOwner owner, BotReload reload, int max)
    {
        if (nextRefusal.TryGetValue(owner, out float next) && Time.time < next)
            return;
        nextRefusal[owner] = Time.time + 10;
        var weapons = owner.WeaponManager;
        Diag(
            $"{owner.Profile?.Nickname} cannot reload (0/{max}): hands {owner.GetPlayer?.HandsController?.GetType().Name}, weapon ready {weapons.IsWeaponReady}, jammed {Jammed(owner)}, malfunction flag {weapons.Malfunctions?.HaveMalfunction()}, no ammo cached {reload.NoAmmoForReloadCached}, retry in {reload._nextReloadTime - Time.time:0.0}s."
        );
    }

    // Whoever last shot at this cheater (hit or near miss), if that was within the last 8 s and they are still alive.
    internal static Player? Attacker(Player player) =>
        Math.Min(SinceHit(player), shotAt.TryGetValue(player, out float t) ? Time.time - t : float.MaxValue) < 8
        && attackers.TryGetValue(player, out var from)
        && from != null
        && from.HealthController?.IsAlive == true
            ? from
            : null;

    internal static void Suspect(Player player, float amount)
    {
        int account = Account(player);
        heat[account] = heat.TryGetValue(account, out float h) ? h + amount : amount;
    }

    // Set by the brain while it drives the bot, so ESP reports only go to bots on their normal AI.
    internal static void SetDriven(Player bot, bool on)
    {
        if (on)
            driven.Add(bot);
        else
            driven.Remove(bot);
    }

    // Every shot from this bot goes to the target until cleared.
    internal static void Aim(Player bot, Player? target)
    {
        if (target is null)
            aims.Remove(bot);
        else
            aims[bot] = target;
    }

    private static float Hash(int account, int salt) => (uint)((account * 2654435761u) ^ (uint)(salt * 40503)) % 10000 / 10000f;

    // Hits feed the anticheat: a cheater landing headshots, or one that soaks bullets with godmode.
    private static bool Damage(Player __instance, DamageInfo damageInfo, EBodyPart bodyPartType)
    {
        if (!Behaviour || accounts.Count == 0)
            return true;
        if (damageInfo.Player?.iPlayer is Player shooter && shooter != __instance && IsCheater(shooter))
        {
            if (Spares(shooter, __instance))
                return false;
            Suspect(shooter, bodyPartType == EBodyPart.Head ? .35f : .12f);
        }
        if (!IsCheater(__instance))
            return true;
        lastHit[__instance] = Time.time;
        // A squadmate's stray round is not someone to fight back against.
        if (damageInfo.Player?.iPlayer is Player from && !IsFriendly(__instance, from))
        {
            attackers[__instance] = from;
            if (from.IsYourPlayer && Has(__instance, Cheat.Vacuum))
                Anger(__instance, from);
        }
        if (!Has(__instance, Cheat.Godmode))
            return true;
        // Two godmode cheaters could never finish each other, so godmode does not hold against another cheater.
        if (damageInfo.Player?.iPlayer is Player attacker && attacker != __instance && IsCheater(attacker))
            return true;
        Suspect(__instance, .3f);
        return false;
    }

    // Bends a shot onto the target only if the gun already points roughly at it, the type's hit roll comes up and the line is clear.
    // So an aimbot still has to turn first, misses now and then, and never shoots through walls.
    private static void Aimbot(Player.FirearmController __instance, ref Vector3 shotPosition, ref Vector3 shotDirection)
    {
        if (
            !behaviour
            || accounts.Count == 0
            || __instance._player is not { IsAI: true } shooter
            || !IsCheater(shooter)
            || !Has(shooter, Cheat.Aimbot | Cheat.Spinbot)
        )
            return;
        if (!aims.TryGetValue(shooter, out var target))
            target = shooter.AIData?.BotOwner?.Memory?.GoalEnemy?.Person as Player;
        if (target == null || target.HealthController?.IsAlive != true || Spares(shooter, target) || IsFriendly(shooter, target))
            return;

        var aim = AimOf(shooter);
        var point = (UnityEngine.Random.value < aim.Head ? target.PlayerBones.Head : target.PlayerBones.Ribcage).position;
        // A spinbot's barrel points anywhere, often into the floor, so its shots leave from the head (silent aim).
        bool spinner = Has(shooter, Cheat.Spinbot);
        var from = spinner ? shooter.PlayerBones.Head.position : shotPosition;
        var want = (point - from).normalized;
        if (!spinner && Vector3.Angle(shotDirection, want) > aim.Snap)
            return;
        if (spinner)
            shotPosition = from + want * .3f;
        if (Physics.Linecast(from, point, LayersMaskController.HighPolyWithTerrainMask))
        {
            // Left alone, a spinner's blocked shot flies wherever the spinning barrel points, often into its own squad.
            if (spinner)
                shotDirection = want;
            return;
        }
        if (UnityEngine.Random.value >= Mathf.Clamp01(aim.Hit * Accuracy(shooter)))
        {
            // A spinner's miss still flies past the target, not wherever the spinning barrel points.
            if (spinner)
                shotDirection = Quaternion.Euler(UnityEngine.Random.Range(-3f, 3f), UnityEngine.Random.Range(-3f, 3f), 0) * want;
            return;
        }
        shotDirection = want;
    }

    private static void Speedhack(MovementContext __instance, ref Vector3 motion, out float __state)
    {
        __state = float.NaN;
        if (speeders.Count == 0 || contextPlayer(__instance) is not { } player || !speeders.Contains(player))
            return;
        float m = SpeedMultiplier(player);
        motion = new Vector3(motion.x * m, motion.y, motion.z * m);
        // The controller's own speed limit would clamp the boost away.
        __state = __instance.CharacterController.SpeedLimit;
        __instance.CharacterController.SpeedLimit = -1f;
    }

    private static void SpeedhackDone(MovementContext __instance, float __state)
    {
        if (!float.IsNaN(__state))
            __instance.CharacterController.SpeedLimit = __state;
    }

    internal static void Tick()
    {
        if (!Singleton<GameWorld>.Instantiated)
            return;
        float now = Time.unscaledTime;
        if ((now >= nextRefresh || refreshSoon) && !fetching)
        {
            nextRefresh = now + 20;
            refreshSoon = false;
            _ = Refresh();
        }

        if (
            spawner is null
            && Singleton<IBotGame>.Instantiated
            && Singleton<IBotGame>.Instance.BotsController?.BotSpawner is { } s
        )
        {
            spawner = s;
            s.OnBotCreated += BotCreated;
        }

        speeders.Clear();
        spinners.Clear();
        alive.Clear();
        if (!Behaviour && !behaviour)
        {
            OrbitCompat.KeepAwake(alive);
            return;
        }
        foreach (var player in Singleton<GameWorld>.Instance.AllAlivePlayersList)
        {
            if (player is not { IsAI: true })
                continue;
            Consider(player);
            if (IsCheater(player))
            {
                alive.Add(player);
                Adopt(player);
                KeepGrounded(player);
            }
        }
        OrbitCompat.KeepAwake(alive);

        // See() rewrites reported, so walk a reused copy instead of allocating one per frame.
        reportedScratch.Clear();
        reportedScratch.AddRange(reported);
        foreach (var pair in reportedScratch)
            if (pair.Value.State == "Spawned" && pair.Value.Player?.HealthController?.IsAlive != true)
                See(pair.Value.Player, "Died", pair.Key);

        bool banRoll = now >= nextBanRoll;
        if (banRoll)
            nextBanRoll = now + 1;
        foreach (var player in alive)
        {
            if (Has(player, Cheat.VoiceSpam))
                Spam(player, now);
            if (Has(player, Cheat.Vacuum))
            {
                Truce(player);
                Vacuum(player);
            }
            // Only while the cheater brain drives. ORBIT or vanilla AI on a sped-up or spinning body overshoots its path,
            // reads that as stuck and vaults, jumps and turns back over and over.
            bool drivenHere = BrainInstalled && driven.Contains(player);
            if (drivenHere && Has(player, Cheat.Speedhack))
            {
                speeders.Add(player);
                if (banRoll && player.Velocity.sqrMagnitude > 1)
                    Suspect(player, .08f);
            }
            if (drivenHere && Has(player, Cheat.Spinbot))
                spinners.Add(player);

            if (Has(player, Cheat.Esp) && !driven.Contains(player))
                Esp(player, now);
            // ORBIT never reloads (it leaves that to SAIN, which cheaters skip), so a cheater it drives is kept loaded here.
            if (banRoll && !driven.Contains(player) && player.AIData?.BotOwner is { } owner && !ClearJam(owner))
                Reload(owner, owner.Memory?.GoalEnemy?.IsVisible == true);
            if (banRoll)
                MaybeBan(player);
            if (banRoll && player.AIData?.BotOwner is { } bot)
                Watch(player, bot);
        }
    }

    // Always on, unlike Log: the lines that explain a stuck or frozen cheater.
    internal static void Diag(string message) => Plugin.Trace("[Cheater] " + message);

    private sealed class Watched
    {
        public Vector3 At;
        public float Since,
            NextLog;
        public string Layer = "";
        public bool Listening,
            SainChecked;
    }

    private static readonly Dictionary<Player, Watched> watched = new();
    private static readonly Dictionary<Player, float> shotAt = new();

    // Once a second per cheater: keeps the game's standby from parking it, hears near misses, and logs who drives it and when it stands still.
    private static void Watch(Player player, BotOwner bot)
    {
        if (!watched.TryGetValue(player, out var w))
            watched[player] = w = new Watched { At = player.Position, Since = Time.time };

        // ORBIT turns standby off when it attaches; without it the game walks a far-off bot to cover and sleeps it for good.
        if (bot.StandBy is { } standBy && (standBy.CanDoStandBy || standBy.StandByType != BotStandByType.active))
        {
            if (standBy.StandByType != BotStandByType.active)
                Diag($"{player.Profile.Nickname} was put on standby ({standBy.StandByType}) by the game, woken.");
            standBy.CanDoStandBy = false;
            standBy.Activate();
        }

        if (!w.Listening && bot.Memory is { } memory)
        {
            w.Listening = true;
            memory.OnBulletNear += (_, source) =>
            {
                if (source is Player from && from != player && !IsFriendly(player, from))
                {
                    shotAt[player] = Time.time;
                    attackers[player] = from;
                }
            };
        }

        if (!w.SainChecked && BrainInstalled)
        {
            w.SainChecked = true;
            if (BrainExclusions.SainOwns(player))
                Diag($"{player.Profile.Nickname} was taken by SAIN before it was known as a cheater; SAIN may still steer it.");
        }

        string layer;
        try
        {
            layer = bot.Brain?.ActiveLayerName() ?? "none";
        }
        catch
        {
            layer = "none";
        }
        if (layer != w.Layer)
        {
            Log($"{player.Profile.Nickname} control: {(w.Layer.Length == 0 ? "spawn" : w.Layer)} -> {layer}.");
            w.Layer = layer;
        }

        if ((player.Position - w.At).sqrMagnitude > 1.5f * 1.5f)
        {
            w.At = player.Position;
            w.Since = Time.time;
            return;
        }
        if (Time.time - w.Since < 30 || Time.time < w.NextLog)
            return;
        w.NextLog = Time.time + 60;
        var mind = CheaterMind.Of(player);
        Diag(
            $"{player.Profile.Nickname} has not moved for {Time.time - w.Since:0}s: layer {layer}, doing {mind.Doing}, wants {mind.Wants}, target {mind.Target?.Profile?.Nickname ?? "none"}, standby {bot.StandBy?.StandByType}, mover moving {bot.Mover?.IsMoving} paused {bot.Mover?.Pause}, jammed {Jammed(bot)} (flag {bot.WeaponManager?.Malfunctions?.HaveMalfunction()}), reloading {bot.WeaponManager?.Reload?.Reloading}, enemy {(bot.Memory?.GoalEnemy?.Person as Player)?.Profile?.Nickname ?? "none"}, under fire {bot.Memory?.IsUnderFire}."
        );
    }

    // A bot on its normal AI with ESP gets told where the nearest player is now and then, so it flanks and pushes like it can see through walls.
    private static void Esp(Player cheater, float now)
    {
        int account = Account(cheater);
        if (
            nextEsp.TryGetValue(account, out float next) && now < next
            || cheater.AIData?.BotOwner is not { BotsGroup: { } group } owner
        )
            return;
        nextEsp[account] = now + UnityEngine.Random.Range(5f, 10f);
        var mind = CheaterMind.Of(cheater);
        if (Time.time < mind.RestUntil)
            return;
        Player? found = null;
        float best = 80 * 80;
        foreach (var p in Singleton<GameWorld>.Instance.AllAlivePlayersList)
        {
            if (
                p is null
                || p.HealthController?.IsAlive != true
                || IsFriendly(cheater, p)
                || mind.Ignores(p)
                || Spares(cheater, p)
                || !mind.Worth(cheater, p)
            )
                continue;
            float weight =
                !p.IsAI ? 1 / Math.Max(.05f, TargetsYou * 2)
                : IsCheater(p) ? 1 / Math.Max(.05f, Rivalry * 2)
                : 1;
            float d = (p.Position - cheater.Position).sqrMagnitude * weight;
            if (d < best)
            {
                best = d;
                found = p;
            }
        }

        if (found is null)
            return;
        try
        {
            if (!group.IsEnemy(found))
                group.AddEnemy(found, EBotEnemyCause.addPlayer);
            group.ReportAboutEnemy(found, EEnemyPartVisibleType.Sence, owner);
        }
        catch (Exception ex)
        {
            Log($"ESP report failed for {cheater.Profile.Nickname}: {ex.Message}");
        }
    }

    // The in-raid anticheat. An average cheater (about 5 suspicion) goes at the base rate; a quiet closet one at a third of it, a flying teleporter several times over.
    private static void MaybeBan(Player player)
    {
        float boost = play.Value<float?>("BlatantBanBoost") ?? 1;
        float suspicion = heat.TryGetValue(Account(player), out float h) ? h : 0;
        float factor = boost <= 0 ? 1 : Mathf.Clamp(.3f + suspicion * boost / 7f, .3f, 6f);
        float chance = (play.Value<float?>("BanPerMinute") ?? 0) / 60f * factor;
        if (chance <= 0 || UnityEngine.Random.value >= chance || player.ActiveHealthController is not { } health)
            return;
        Log($"{player.Profile.Nickname} got banned mid-raid at {suspicion:0.0} suspicion.");
        See(player, "Banned");
        aims.Remove(player);
        health.Kill(EDamageType.Undefined);
        if (play.Value<bool?>("BanNotice") ?? true)
        {
            try
            {
                NotificationManager.DisplayMessageNotification(
                    $"{player.Profile.Nickname} was banned for cheating.",
                    ENotificationDurationType.Long,
                    ENotificationIconType.Alert
                );
            }
            catch (Exception ex)
            {
                Log("Ban notice failed: " + ex.Message);
            }
        }

        _ = ReportBan(Account(player));
    }

    // Lets the server retire the account and maybe bring the cheater back on a new one.
    private static async Task ReportBan(int account)
    {
        try
        {
            await RequestHandler.PostJsonAsync(
                "/pbt/raid/banned",
                new JObject { ["AccountId"] = account }.ToString(Newtonsoft.Json.Formatting.None)
            );
        }
        catch (Exception ex)
        {
            Log("Ban report failed: " + ex.Message);
        }
    }

    // How far a vacuum reaches. Without BigBrain nothing walks the bot to loot, so it reaches across the map like it used to.
    internal static float VacuumReach => BrainInstalled ? 6 : 150;

    // Stuck at the closest point it can reach (a locked marked room, a fenced yard), it pulls through the wall from this far.
    private const float StuckReach = 15;

    // A cluster: loot within this many metres of the item it is planned around.
    private const float StopRadius = 25;

    // Below this an item is not worth the trip, unless the map has nothing better left.
    private const int Worth = 15000;

    private static EFT.Interactive.LootableContainer[]? containers;

    private readonly record struct Loot(Item Item, Vector3 Position, int Price);

    // Loose items and what sits in containers, worth taking. Weapons and quest items stay.
    private static List<Loot> Scan(CheaterMind mind)
    {
        var found = new List<Loot>();
        var loose = Singleton<GameWorld>.Instance.LootItems;
        for (int i = 0; i < loose.Count; i++)
        {
            var item = loose.GetByIndex(i);
            if (item != null && item is not EFT.Interactive.Corpse && item.Item is { } it)
                Consider(found, mind, it, item.transform.position);
        }

        // Bots spawning with the raid can scan before containers exist.
        if (containers is null || containers.Length == 0)
            containers = UnityEngine.Object.FindObjectsOfType<EFT.Interactive.LootableContainer>();
        foreach (var container in containers)
        {
            if (
                container == null
                || container.ItemOwner?.RootItem is not EFT.InventoryLogic.CompoundItem root
                || root.Grids is null
            )
                continue;
            var at = container.transform.position;
            foreach (var grid in root.Grids)
                if (grid?.Items is { } items)
                    foreach (var item in items)
                        if (item is not null)
                            Consider(found, mind, item, at);
        }

        return found;
    }

    private static void Consider(List<Loot> found, CheaterMind mind, Item item, Vector3 at)
    {
        if (item.QuestItem || item is EFT.InventoryLogic.Weapon || mind.Skip.Contains(item))
            return;
        int each = prices.TryGetValue(item.TemplateId.ToString(), out int known) ? known : item.Template.CreditsPrice;
        int price = (int)Math.Min(int.MaxValue, (long)each * Math.Max(1, item.StackObjectsCount));
        if (price > 0)
            found.Add(new Loot(item, at, price));
    }

    // Richest cluster on the map, clear it, next one, then an exit. Pulls are real pickup transactions, so loot drops with the body.
    private static void Vacuum(Player player)
    {
        var mind = CheaterMind.Of(player);
        if (mind.Pulling || Time.time < mind.NextPull)
            return;
        // Leaving with no exit it could reach: look again now and then, an exit may have opened.
        if (mind.Leaving)
        {
            mind.NextPull = Time.time + 30;
            if (BrainInstalled && mind.Exit is null)
                PickExit(player, mind);
            return;
        }
        mind.NextPull = Time.time + UnityEngine.Random.Range(1.5f, 3f);
        if (mind.HaulTarget == 0)
            mind.HaulTarget = (long)(300_000 + Hash(Account(player), 34) * 1_200_000);
        var controller = player.InventoryController;
        var bags = Bags(controller);
        // Misses only mean the last few items did not fit. Room left means it keeps going, those items are already skipped.
        if (mind.Full && bags.Length > 0 && Fill(bags) < .8f)
        {
            mind.Full = false;
            mind.Misses = 0;
        }
        if (bags.Length == 0 || mind.Full)
        {
            Leave(player, mind, "has no room left");
            return;
        }
        if (BrainInstalled && Time.time >= mind.LeaveAt)
        {
            Leave(player, mind, "has been at it long enough");
            return;
        }

        var loot = Scan(mind);
        // Nothing found at all is a scan problem, not an empty map: wait and look again rather than leave.
        if (loot.Count == 0)
        {
            Log(
                $"{player.Profile.Nickname} sees no loot ({Singleton<GameWorld>.Instance.LootItems.Count} loose items, {containers?.Length ?? 0} containers on the map)."
            );
            mind.NextPull = Time.time + 10;
            return;
        }
        var pos = player.Position;
        float reach = VacuumReach;
        bool rich = loot.Exists(l => l.Price >= Worth);

        // In reach: everything worth it, best first. A stuck bot reaches further for the item it was walking to.
        var near = loot.Where(l =>
                (l.Position - pos).sqrMagnitude <= reach * reach
                || mind.Stuck > 0 && l.Item == mind.LootItem && (l.Position - pos).sqrMagnitude <= StuckReach * StuckReach
            )
            .Where(l => !rich || l.Price >= Worth / 3)
            .OrderByDescending(l => l.Price)
            .Take(10)
            .ToList();
        if (near.Count > 0)
        {
            _ = Pull(player, mind, bags, near, UnityEngine.Random.Range(2, 5));
            return;
        }

        if (!BrainInstalled)
            return;

        // The item it was walking to, unreachable even after a teleport: give up on it.
        if (mind.Stuck >= 2 && mind.LootItem is { } lost)
        {
            mind.Skip.Add(lost);
            Log($"{player.Profile.Nickname} cannot get to {lost.TemplateId} and skips it.");
        }

        if (
            mind.Stop is { } stop
            && Next(
                player,
                mind,
                controller,
                bags,
                loot.Where(l => (l.Position - stop).sqrMagnitude <= StopRadius * StopRadius && (!rich || l.Price >= Worth / 3))
            )
        )
            return;
        if (mind.Stop is not null)
        {
            mind.Stop = null;
            Log(
                $"{player.Profile.Nickname} cleared a spot ({++mind.Stops} so far, {mind.Looted} items worth {mind.Haul:N0} of {mind.HaulTarget:N0} RUB)."
            );
        }
        if (mind.Haul >= mind.HaulTarget)
        {
            Leave(player, mind, $"got what it came for ({mind.Haul:N0} RUB)");
            return;
        }

        if (!Plan(player, mind, controller, bags, rich ? loot.Where(l => l.Price >= Worth).ToList() : loot))
        {
            mind.LootSpot = null;
            mind.LootItem = null;
            // Nothing anywhere that fits any more.
            if (++mind.Misses >= 3 && Fill(bags) >= .8f)
                Leave(player, mind, $"is full ({loot.Count} items around, none fit)");
            else
                mind.NextPull = Time.time + UnityEngine.Random.Range(4f, 8f);
        }
    }

    // Walks to the best item in the cluster that still fits, nearer ones first.
    private static bool Next(
        Player player,
        CheaterMind mind,
        InventoryController controller,
        CompoundItem[] bags,
        IEnumerable<Loot> cluster
    )
    {
        // Sticks with the item it is walking to. Re-ranking as it moved flipped it between items and reset its stuck count.
        var ranked = cluster
            .OrderByDescending(l => l.Item == mind.LootItem)
            .ThenByDescending(l => l.Price / (1 + Vector3.Distance(l.Position, player.Position) / 20f));
        foreach (var l in ranked.Take(10))
        {
            if (!Place(l.Item, controller, bags).Succeeded)
                continue;
            if (mind.LootItem != l.Item)
            {
                mind.Stuck = 0;
                Log(
                    $"{player.Profile.Nickname} heads for {l.Item.TemplateId} ({l.Price:N0} RUB) {Vector3.Distance(l.Position, player.Position):0} m away."
                );
            }
            mind.LootSpot = l.Position;
            mind.LootItem = l.Item;
            mind.Misses = 0;
            return true;
        }

        return false;
    }

    // Picks the richest cluster on the map, worth the walk: total value in 25 m around each good item, a little less the further it is.
    private static bool Plan(
        Player player,
        CheaterMind mind,
        InventoryController controller,
        CompoundItem[] bags,
        List<Loot> loot
    )
    {
        var pos = player.Position;
        var seeds = loot.OrderByDescending(l => l.Price).Take(40).ToList();
        var ranked = new List<(Loot Seed, float Value, float Score)>();
        foreach (var seed in seeds)
        {
            float value = 0;
            foreach (var l in loot)
                if ((l.Position - seed.Position).sqrMagnitude <= StopRadius * StopRadius)
                    value += l.Price;
            ranked.Add((seed, value, value / (1 + Vector3.Distance(seed.Position, pos) / 250f)));
        }

        foreach (var (seed, value, _) in ranked.OrderByDescending(r => r.Score))
        {
            // Bags only fill up, so what does not fit now never will.
            if (!Place(seed.Item, controller, bags).Succeeded)
            {
                mind.Skip.Add(seed.Item);
                continue;
            }
            mind.Stop = seed.Position;
            Log(
                $"{player.Profile.Nickname} plans a run on {value:N0} RUB of loot {Vector3.Distance(seed.Position, pos):0} m away."
            );
            return Next(
                player,
                mind,
                controller,
                bags,
                loot.Where(l => (l.Position - seed.Position).sqrMagnitude <= StopRadius * StopRadius)
            );
        }

        return false;
    }

    private static void Leave(Player player, CheaterMind mind, string why)
    {
        mind.Leaving = true;
        mind.Full = true;
        mind.Stop = null;
        mind.LootSpot = null;
        mind.LootItem = null;
        Log($"{player.Profile.Nickname} {why} after vacuuming {mind.Looted} items and heads out.");
        if (BrainInstalled)
            PickExit(player, mind);
    }

    // The nearest exit a bot can use on foot: open, no car, train, switch or co-op requirement, and not one it already failed to reach.
    internal static void PickExit(Player player, CheaterMind mind)
    {
        mind.Exit = null;
        mind.ExitTries = 0;
        if (Singleton<GameWorld>.Instance.ExfiltrationController?.ExfiltrationPoints is not { } exits)
            return;
        EFT.Interactive.ExfiltrationPoint? best = null,
            fallback = null;
        Vector3 bestSpot = default,
            fallbackSpot = default;
        float nearest = float.MaxValue,
            nearestFallback = float.MaxValue;
        foreach (var exit in exits)
        {
            if (
                exit == null
                || mind.BadExits.Contains(exit)
                || exit.Status == EFT.Interactive.EExfiltrationStatus.NotPresent
                || exit.Settings?.ExfiltrationType == EFT.Interactive.EExfiltrationType.SharedTimer
                || exit.Requirements?.Any(r =>
                    r.Requirement
                        is EFT.Interactive.ERequirementState.Train
                            or EFT.Interactive.ERequirementState.ScavCooperation
                            or EFT.Interactive.ERequirementState.WorldEvent
                ) == true
                || !UnityEngine.AI.NavMesh.SamplePosition(
                    exit.transform.position,
                    out var hit,
                    8f,
                    UnityEngine.AI.NavMesh.AllAreas
                )
            )
                continue;
            float d = Vector3.Distance(hit.position, player.Position);
            bool open =
                exit.Status is EFT.Interactive.EExfiltrationStatus.RegularMode or EFT.Interactive.EExfiltrationStatus.Countdown;
            if (open && d < nearest)
            {
                nearest = d;
                best = exit;
                bestSpot = hit.position;
            }
            else if (!open && d < nearestFallback)
            {
                nearestFallback = d;
                fallback = exit;
                fallbackSpot = hit.position;
            }
        }

        mind.Exit = best ?? fallback;
        mind.ExitSpot = best is not null ? bestSpot : fallbackSpot;
        if (mind.Exit is { } chosen)
            Log(
                $"{player.Profile.Nickname} heads for {chosen.Settings?.Name} {Vector3.Distance(mind.ExitSpot, player.Position):0} m away."
            );
        else
            Log($"{player.Profile.Nickname} has no exit it can reach and plays on with its loot.");
    }

    // Leaves the raid with its loot, the way bot mods extract a bot.
    internal static void Extract(Player player)
    {
        if (player.AIData?.BotOwner is not { } owner || !extracted.Add(player))
            return;
        var mind = CheaterMind.Of(player);
        Log($"{player.Profile.Nickname} extracted with {mind.Looted} vacuumed items worth {mind.Haul:N0} RUB.");
        See(player, "Extracted");
        try
        {
            // Same as SAIN's extract: other bots otherwise keep it in their enemy lists.
            if (player.HealthController is ActiveHealthController health)
                health.IsAlive = false;
            owner.LeaveData.RemoveFromMap();
        }
        catch (Exception ex)
        {
            Log($"Extract failed for {player.Profile.Nickname}: {ex.Message}");
        }
    }

    // Backpack first, then rig and pockets. Never the secure container, so the loot drops with the body.
    private static EFT.InventoryLogic.CompoundItem[] Bags(InventoryController controller)
    {
        var equipment = controller.Inventory.Equipment;
        return new[] { EquipmentSlot.Backpack, EquipmentSlot.TacticalVest, EquipmentSlot.Pockets }
            .Select(slot => equipment.GetSlot(slot).ContainedItem as EFT.InventoryLogic.CompoundItem)
            .Where(bag => bag is not null)
            .ToArray()!;
    }

    // Share of the bags' cells in use, its own kit included since that takes room too.
    private static float Fill(EFT.InventoryLogic.CompoundItem[] bags)
    {
        int total = 0,
            used = 0;
        foreach (var bag in bags)
            if (bag.Grids is { } grids)
                foreach (var grid in grids)
                {
                    if (grid is null)
                        continue;
                    total += grid.GridWidth * grid.GridHeight;
                    foreach (var item in grid.Items)
                    {
                        var size = item.CalculateCellSize();
                        used += size.X * size.Y;
                    }
                }
        return total == 0 ? 1 : Math.Min(1, (float)used / total);
    }

    private static Diz.LanguageExtensions.OperationResult<IItemOperationResult> Place(
        Item item,
        InventoryController controller,
        EFT.InventoryLogic.CompoundItem[] bags
    ) => ItemManipulator.QuickFindAppropriatePlace(item, controller, bags, ItemManipulator.EMoveItemOrder.PickUp, true);

    // Same steps as BotItemTaker: the pickup animation, then the move as a network transaction.
    private static async Task Pull(
        Player player,
        CheaterMind mind,
        EFT.InventoryLogic.CompoundItem[] bags,
        List<Loot> picks,
        int take
    )
    {
        mind.Pulling = true;
        int got = 0,
            tried = 0;
        try
        {
            var controller = player.InventoryController;
            foreach (var (item, at, price) in picks)
            {
                if (got >= take || player.HealthController?.IsAlive != true)
                    break;
                // Loose items have no address. One that ended up in an inventory (someone picked it up) is left alone.
                if (item.CurrentAddress?.GetOwnerOrNull() is InventoryController)
                    continue;
                var place = Place(item, controller, bags);
                if (!place.Succeeded)
                {
                    mind.Skip.Add(item);
                    continue;
                }
                tried++;
                float distance = Vector3.Distance(at, player.Position);
                var ready = new TaskCompletionSource<bool>();
                try
                {
                    player.CurrentManagedState.Pickup(true, () => ready.TrySetResult(true));
                    // A busy hands controller may never call back.
                    await Task.WhenAny(ready.Task, Task.Delay(1500));
                    if (player.HealthController?.IsAlive != true)
                        break;
                    var result = await controller.TryRunNetworkTransaction(place, null);
                    if (result.Failed)
                    {
                        mind.Skip.Add(item);
                        continue;
                    }
                }
                finally
                {
                    try
                    {
                        player.CurrentManagedState.Pickup(false, null);
                        player.UpdateInteractionCast();
                    }
                    catch { }
                }

                got++;
                mind.Looted++;
                mind.Haul += price;
                mind.Misses = 0;
                if (item == mind.LootItem)
                {
                    mind.LootItem = null;
                    mind.LootSpot = null;
                    mind.Stuck = 0;
                }
                Suspect(player, distance > 3 ? 1 : .3f);
                Log(
                    $"{player.Profile.Nickname} vacuumed {item.TemplateId} ({price:N0} RUB) from {distance:0} m, {mind.Looted} so far."
                );
                See(player, "Spawned");
            }
        }
        catch (Exception ex)
        {
            Log($"Vacuum failed for {player.Profile.Nickname}: {ex.Message}");
        }
        finally
        {
            mind.Pulling = false;
        }

        // Things in reach but nothing fits any more.
        if (got == 0 && tried == 0 && ++mind.Misses >= 3)
            mind.Full = true;
        // Pulls again soon while there is more in reach.
        else if (got > 0)
            mind.NextPull = Time.time + UnityEngine.Random.Range(.5f, 1.2f);
    }

    // "Scav ahead" or "Hold fire" on a macro: each line cut off a split second in by the next, like a key held down.
    private static void Spam(Player player, float now)
    {
        int account = Account(player);
        if (nextLine.TryGetValue(account, out float next) && now < next || player.Speaker is null)
            return;
        // Only within earshot, so far-off spammers do not tie up the voice pool.
        if (Singleton<GameWorld>.Instance.MainPlayer is not { } me || (me.Position - player.Position).sqrMagnitude > 80 * 80)
        {
            nextLine[account] = now + 1;
            return;
        }

        var phrase = Hash(account, 4) < .5f ? EPhraseTrigger.Scav : EPhraseTrigger.HoldFire;
        // Play() skips while the last line is still running and goes through the group blockers, so it only ever
        // got whole lines. Shut + PlayDirectRandom restarts the speech source at once.
        player.Speaker.Shut();
        player.Speaker.PlayDirectRandom(phrase);
        nextLine[account] = now + UnityEngine.Random.Range(.1f, .22f);
    }

    // Tells the server what happened to a cheater, so the editor shows who is in the raid and what became of them.
    internal static void See(Player? player, string state, int account = 0)
    {
        if (account == 0)
            account = Account(player);
        if (account == 0 || reported.TryGetValue(account, out var last) && last.State is "Died" or "Banned" or "Extracted")
            return;
        reported[account] = (player, state);
        int looted = player is null ? 0 : CheaterMind.Of(player).Looted;
        _ = Post(account, state, looted);
    }

    private static async Task Post(int account, string state, int looted)
    {
        try
        {
            await RequestHandler.PostJsonAsync(
                "/pbt/raid/cheater-seen",
                new JObject
                {
                    ["RaidId"] = raidId,
                    ["AccountId"] = account,
                    ["State"] = state,
                    ["Looted"] = looted,
                }.ToString(Newtonsoft.Json.Formatting.None)
            );
        }
        catch (Exception ex)
        {
            Log("Cheater report failed: " + ex.Message);
        }
    }

    private static async Task Refresh()
    {
        fetching = true;
        try
        {
            Apply(await RequestHandler.PostJsonAsync("/pbt/raid/cheaters", RosterRequest()));
        }
        catch (Exception ex)
        {
            Plugin.Report("Cheater roster unavailable: " + ex.Message);
        }
        finally
        {
            fetching = false;
        }
    }

    private static void Apply(string json)
    {
        var response = JObject.Parse(json);
        if (response.Value<int>("ProtocolVersion") != 2)
            return;
        behaviour = response.Value<bool>("Behaviour");
        bool changed = false;
        if (response["Play"] is JObject chances && !JToken.DeepEquals(chances, play))
        {
            play = chances;
            changed = true;
        }

        if (response["Table"] is JObject types && !JToken.DeepEquals(types, table))
        {
            table = types;
            changed = true;
        }

        foreach (var entry in (response["Cheaters"] as JArray ?? new JArray()).OfType<JObject>())
        {
            int id = entry.Value<int>("AccountId");
            var cheats = Cheat.None;
            foreach (var name in entry["Cheats"] as JArray ?? new JArray())
                if (Enum.TryParse(name.Value<string>(), out Cheat c))
                    cheats |= c;
            var server = new Rolled(
                Enum.TryParse(entry.Value<string>("Type"), out CheaterType t) ? t : CheaterType.Closet,
                cheats,
                entry.Value<float?>("AimAccuracy") ?? .7f,
                entry.Value<float?>("ReactionTime") ?? 1f,
                entry.Value<float?>("SpeedMultiplier") ?? 2.2f
            );
            if (!fromServer.TryGetValue(id, out var old) || old != server)
            {
                fromServer[id] = server;
                rolled.Remove(id);
            }

            if (accounts.Add(id))
                Log($"Account {id} is a {server.Type} cheater in this raid.");
        }

        if (changed)
            rolled.Clear();
    }
}
