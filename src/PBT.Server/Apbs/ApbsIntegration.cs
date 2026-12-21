using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SPTarkov.Server.Core.Generators.Bot;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Bot;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Bots;
using SPTarkov.Server.Core.Services.Bot;

namespace PBT.Server;

internal static class ApbsIntegration
{
    internal sealed class Scope(MongoId session, BotGenerationDetails details)
    {
        internal MongoId Session = session;
        internal BotGenerationDetails Details = details;
        internal Career? Career;
        internal int Level;
        internal int Experience;
        internal bool LevelConfirmed;

        // Rolled once per bot, since APBS asks for the tier several times.
        internal int? TierShift;
    }

    [ThreadStatic]
    internal static Scope? Current;
    private static MethodInfo? prefix;
    private static MethodInfo? population;
    private static object? tierHelper;
    private static MethodInfo? tierMethod;
    private static MethodInfo? levelMethod;
    private static MethodInfo? nameMethod;
    private static MethodInfo? editionMethod;
    private static MethodInfo? editionPrefix;
    private const string Owner = "com.local.pbt.apbs";

    internal static void Install(Harmony harmony, Assembly apbs)
    {
        var type =
            apbs.GetType("ProgressiveBotSystem.Patches.GenerateBotLevel")
            ?? throw new MissingMethodException("APBS level patch type unavailable.");
        if (apbs.GetName().Version?.Major != 2)
        {
            throw new NotSupportedException("APBS major version is not supported by this adapter.");
        }

        prefix = AccessTools.Method(
            type,
            "Prefix",
            [typeof(RandomisedBotLevelResult).MakeByRefType(), typeof(MinMax<int>), typeof(BotGenerationDetails), typeof(BotBase)]
        );
        population = AccessTools.Method(
            apbs.GetType("ProgressiveBotSystem.Helpers.BotLevelPopulationHelper"),
            "GenerateLevel",
            [typeof(BotGenerationDetails), typeof(MinMax<int>), typeof(int)]
        );
        var tierHelperField = AccessTools.Field(type, "_tierHelper");
        tierHelper = tierHelperField?.GetValue(null);
        tierMethod = tierHelper is null ? null : AccessTools.Method(tierHelper.GetType(), "GetTierByLevel", [typeof(int)]);
        if (
            prefix?.ReturnType != typeof(bool)
            || population is null
            || population.IsStatic
            || population.ReturnType.GetProperty("Level")?.PropertyType != typeof(int)
            || tierMethod?.ReturnType != typeof(int)
            || !prefix.IsStatic
        )
        {
            throw new MissingMethodException("APBS synchronous level contract differs from the supported shape.");
        }

        var calls = Calls(prefix);
        int levelIndex = calls.FindIndex(m => m == population);
        if (levelIndex < 0 || !calls.Skip(levelIndex + 1).Any(m => m == tierMethod))
        {
            throw new NotSupportedException("APBS tier calculation does not follow the supported level sequence.");
        }

        levelMethod = AccessTools.Method(typeof(BotLevelGenerator), nameof(BotLevelGenerator.GenerateBotLevel));
        nameMethod = AccessTools.Method(typeof(BotNameService), nameof(BotNameService.GenerateUniqueBotNickname));

        var generate = AccessTools.Method(
            typeof(BotGenerator),
            "GenerateBot",
            [typeof(MongoId), typeof(BotBase), typeof(BotType), typeof(BotGenerationDetails)]
        );
        var prepare = AccessTools.Method(
            typeof(BotGenerator),
            nameof(BotGenerator.PrepareAndGenerateBot),
            [typeof(MongoId), typeof(BotGenerationDetails)]
        );
        if (levelMethod is null || nameMethod?.ReturnType != typeof(string) || generate is null || prepare is null)
        {
            throw new MissingMethodException("Native generation contract unavailable.");
        }

        var nativeCalls = Calls(generate);
        if (
            nativeCalls.FindIndex(m => m == levelMethod) < 0
            || nativeCalls.FindIndex(m => m == nameMethod) <= nativeCalls.FindIndex(m => m == levelMethod)
            || Harmony.GetPatchInfo(generate)?.Transpilers.Count > 0
        )
        {
            throw new NotSupportedException("Native generation/name ordering differs or has a transpiler owner.");
        }

        if (!OwnershipMatches())
        {
            throw new NotSupportedException("APBS is inactive or another mod owns the level/name contract.");
        }

        editionMethod = AccessTools.Method(typeof(BotGenerator), "SetRandomisedGameVersionAndCategory", [typeof(Info)]);
        editionPrefix = AccessTools.Method(
            apbs.GetType("ProgressiveBotSystem.Patches.SetRandomisedGameVersionAndCategoryPatch"),
            "Prefix"
        );
        if (
            editionMethod?.ReturnType != typeof(string)
            || editionPrefix is null
            || Harmony.GetPatchInfo(editionMethod)?.Prefixes.Any(p => p.PatchMethod == editionPrefix) != true
        )
        {
            throw new MissingMethodException("APBS account-edition contract unavailable.");
        }

        if (!OwnershipMatches())
        {
            throw new NotSupportedException("Account-edition generation has an unsupported owner.");
        }

        harmony.Patch(
            prepare,
            prefix: new HarmonyMethod(typeof(ApbsIntegration), nameof(Begin)) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(ApbsIntegration), nameof(End)) { priority = Priority.Last }
        );
        harmony.Patch(population, postfix: new HarmonyMethod(typeof(ApbsIntegration), nameof(Range)));
        harmony.Patch(prefix, postfix: new HarmonyMethod(typeof(ApbsIntegration), nameof(LevelFinished)));
        harmony.Patch(nameMethod, prefix: new HarmonyMethod(typeof(ApbsIntegration), nameof(Name)));
        harmony.Patch(
            editionMethod,
            prefix: new HarmonyMethod(typeof(ApbsIntegration), nameof(Edition)) { priority = Priority.First }
        );
    }

    private static bool OwnershipMatches()
    {
        var levels = Harmony.GetPatchInfo(levelMethod!);
        if (levels?.Prefixes.Any(p => p.PatchMethod == prefix) != true)
        {
            return false;
        }

        foreach (var method in new[] { levelMethod!, nameMethod!, prefix!, population! })
        {
            var patches = Harmony.GetPatchInfo(method);
            if (patches is null)
            {
                continue;
            }

            if (
                patches
                    .Prefixes.Concat(patches.Postfixes)
                    .Concat(patches.Transpilers)
                    .Concat(patches.Finalizers)
                    .Any(p => p.owner != Owner && (method != levelMethod || p.PatchMethod != prefix))
            )
            {
                return false;
            }
        }

        if (
            editionMethod is not null
            && Harmony.GetPatchInfo(editionMethod) is { } editionOwners
            && editionOwners
                .Prefixes.Concat(editionOwners.Postfixes)
                .Concat(editionOwners.Transpilers)
                .Concat(editionOwners.Finalizers)
                .Any(p => p.owner != Owner && p.PatchMethod != editionPrefix)
        )
        {
            return false;
        }

        return true;
    }

    private static void Begin(MongoId sessionId, BotGenerationDetails botGenerationDetails, out Scope? __state)
    {
        __state = Current;
        Current = null;
        var store = PopulationStore.Active;
        if (store?.Ready != true || !store.ApbsEnabled || !botGenerationDetails.IsPmc || botGenerationDetails.IsPlayerScav)
        {
            return;
        }

        try
        {
            if (!OwnershipMatches())
            {
                store.DisableApbs("Generation owners changed after startup.");
                return;
            }

            Current = new(sessionId, botGenerationDetails);
        }
        catch (Exception ex)
        {
            store.DisableApbs(ex.Message);
        }
    }

    private static void End(Exception? __exception, Scope? __state)
    {
        try
        {
            if (__exception is not null && Current?.Career is { } career)
            {
                PopulationStore.Active?.ReleaseApbsReservation(Current.Session, career.Id);
            }
        }
        finally
        {
            Current = __state;
        }
    }

    // APBS rolled a level for this PMC. Swap in the career nearest to it; LevelFinished writes the career's level.
    private static void Range(object __result, MinMax<int> templateBounds)
    {
        var scope = Current;
        var store = PopulationStore.Active;
        if (scope is null || scope.Career is not null || store?.Ready != true || templateBounds is null)
        {
            return;
        }

        try
        {
            int rolled = (int)__result.GetType().GetProperty("Level")!.GetValue(__result)!;
            int window = Math.Max(6, rolled / 3);
            int min = Math.Max(Math.Max(1, templateBounds.Min), rolled - window);
            int max = Math.Min(templateBounds.Max, rolled + window);
            if (max < min || !store.SelectApbsCareer(scope, min, max, rolled))
                return;
        }
        catch (Exception ex)
        {
            store.Report(ex);
        }
    }

    private static void LevelFinished(ref RandomisedBotLevelResult __0, bool __result, BotGenerationDetails botGenerationDetails, BotBase bot)
    {
        var scope = Current;
        if (scope?.Career is null)
        {
            return;
        }

        if (__result)
        {
            PopulationStore.Active?.ReleaseApbsReservation(scope.Session, scope.Career.Id);
            scope.Career = null;

            return;
        }

        scope.LevelConfirmed = true;
        __0 = new() { Level = scope.Level, Exp = scope.Experience };

        // APBS stored the tier of its own roll, not of the career's level.
        int tier = (int)tierMethod!.Invoke(tierHelper, [scope.Level])!;
        botGenerationDetails.ExtensionData ??= new();
        botGenerationDetails.ExtensionData["Tier"] = tier;
        if (bot.Info is { } info)
        {
            info.ExtensionData ??= new();
            info.ExtensionData["Tier"] = tier;
        }
    }

    private static bool Name(ref string __result)
    {
        if (Current is not { LevelConfirmed: true, Career: { } career })
        {
            return true;
        }

        __result = career.Name;

        return false;
    }

    private static bool Edition(Info __0, ref string __result)
    {
        if (Current is not { LevelConfirmed: true, Career: { } career })
        {
            return true;
        }

        PopulationStore.ApplyAccountIdentity(career, __0);
        __result = career.GameVersion;

        return false;
    }

    private static List<MethodBase> Calls(MethodInfo method)
    {
        var result = new List<MethodBase>();
        byte[] il = method.GetMethodBody()?.GetILAsByteArray() ?? [];
        var codes = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode))
            .Select(f => (OpCode)f.GetValue(null)!)
            .GroupBy(c => unchecked((ushort)c.Value))
            .ToDictionary(g => g.Key, g => g.First());

        for (int offset = 0; offset < il.Length; )
        {
            ushort key = il[offset++];
            if (key == 0xfe)
                key = (ushort)(0xfe00 | il[offset++]);
            var op = codes[key];
            if (op.OperandType == OperandType.InlineMethod)
            {
                var target = method.Module.ResolveMethod(BitConverter.ToInt32(il, offset));
                if (target is not null)
                {
                    result.Add(target);
                }
            }

            offset += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => 4,
            };
        }

        return result;
    }
}

public sealed partial class PopulationStore
{
    private Harmony? apbsHarmony;
    private bool apbsAvailable;
    public string GenerationMode { get; private set; } = "initializing";
    public long ApbsMatched { get; private set; }
    public long ApbsFallback { get; private set; }
    internal bool ApbsEnabled => apbsAvailable && policy.EnableApbsCareerIntegration;

    private void InstallApbsIntegration()
    {
        var apbs = AppDomain
            .CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name?.Contains("progressivebotsystem", StringComparison.OrdinalIgnoreCase) == true);
        if (apbs is null)
        {
            throw new InvalidOperationException("Required APBS assembly is unavailable.");
        }

        apbsHarmony = new("com.local.pbt.apbs");
        try
        {
            ApbsIntegration.Install(apbsHarmony, apbs);
            apbsAvailable = true;
            GenerationMode = "APBS career bridge available";
            apbsVersion = apbs.GetName().Version?.ToString(3) ?? "";
        }
        catch (Exception ex)
        {
            apbsHarmony.UnpatchSelf();
            DisableApbs(ex.Message);
        }
    }

    internal void DisableApbs(string reason)
    {
        apbsAvailable = false;
        GenerationMode = "APBS observation only: " + reason;
        logger.Warning("[PBT] APBS career bridge inactive; generated profiles remain available. " + reason);
    }

    internal bool SelectApbsCareer(
        ApbsIntegration.Scope scope,
        int minimum,
        int maximum,
        int rolled
    )
    {
        lock (gate)
        {
            if (!Ready)
            {
                return false;
            }

            string session = scope.Session.ToString();
            if (!reservedCareers.TryGetValue(session, out var used))
            {
                reservedCareers.Add(session, used = new());
            }

            string map = MapKey(scope.Details.Location);
            if (DebugCheater(session, scope.Details.Side ?? "", used) is { } cheat)
            {
                scope.Career = cheat;
                scope.Level = Level(cheat.Experience);
                scope.Experience = cheat.Experience;
                used.Add(cheat.Id);
                ApbsMatched++;
                return true;
            }

            // Careers still playing out a story from your last raid are busy elsewhere.
            var storied = population.PendingStories.Values.Select(s => s.CareerId).ToHashSet();
            var candidates = population
                .Careers.Values.Where(c =>
                    !c.Retired
                    && c.Side.Equals(scope.Details.Side, StringComparison.OrdinalIgnoreCase)
                    && !used.Contains(c.Id)
                    && !storied.Contains(c.Id)
                )
                .Select(c => new
                {
                    Career = c,
                    Level = Level(c.Experience),
                    Weight = RaidWeight(c, map) * MatchBoost(session, map, c.Id),
                })
                .Where(c => c.Level >= minimum && c.Level <= maximum && c.Weight > 0)
                .ToArray();

            if (candidates.Length == 0)
            {
                PoolNotice(
                    session,
                    "empty",
                    $"No PBT career left for a {scope.Details.Side} PMC at level {minimum}-{maximum} on {map}. Further PMCs like it are plain APBS bots."
                );
                ApbsFallback++;
                return false;
            }

            (Career Career, int Level, double Weight)[] nearest;
            var mates = squadNext.TryGetValue(session, out var next)
                ? candidates.Where(c => next.Contains(c.Career.Id)).ToArray()
                : [];
            var matched = candidates.Where(c => MatchBoost(session, map, c.Career.Id) > 1).ToArray();
            if (matched.Length == 0 && lobbies.TryGetValue(session, out var lobby) && lobby.Map == map && lobby.Careers.Count > 0)
                PoolNotice(
                    session,
                    "lobby",
                    $"All {lobby.Careers.Count} lobby careers on {map} are used up. Further PMCs come from the wider PBT population."
                );
            if (mates.Length > 0 && Random.Shared.NextDouble() < .85)
            {
                nearest = mates.Select(c => (c.Career, c.Level, c.Weight)).ToArray();
            }
            else if (matched.Length > 0)
            {
                nearest = matched.Select(c => (c.Career, c.Level, c.Weight)).ToArray();
            }
            else
            {
                int distance = candidates.Min(c => Math.Abs(c.Level - rolled));

                // Slack lets queueing and transiting careers beat an exact level match.
                nearest = candidates
                    .Where(c => Math.Abs(c.Level - rolled) <= distance + 2 || MatchBoost(session, map, c.Career.Id) > 1)
                    .Select(c => (c.Career, c.Level, Weight: c.Weight / (1 + Math.Max(0, Math.Abs(c.Level - rolled) - distance))))
                    .ToArray();
            }

            double roll = Random.Shared.NextDouble() * nearest.Sum(c => c.Weight);
            var selected = nearest[^1];
            foreach (var candidate in nearest)
            {
                roll -= candidate.Weight;
                if (roll <= 0)
                {
                    selected = candidate;
                    break;
                }
            }

            scope.Career = selected.Career;
            scope.Level = selected.Level;
            scope.Experience = selected.Career.Experience;
            used.Add(selected.Career.Id);
            QueueSquadmates(session, selected.Career, used);
            ApbsMatched++;
            bool profileKit = policy.RetainProfileGearInRaid && !selected.Career.NeedsRegear && selected.Career.VisibleLoadout;
            logger.Info(
                $"[PBT] PMC {used.Count} on {(map.Length > 0 ? map : "this raid")} is {selected.Career.Name} (level {selected.Level}), "
                    + (
                        profileKit ? "gear from the PBT profile."
                        : policy.RetainProfileGearInRaid ? "no profile kit yet, APBS gear."
                        : "gear rolled by APBS."
                    )
            );

            return true;
        }
    }

    internal void ReleaseApbsReservation(MongoId session, string id)
    {
        lock (gate)
            if (reservedCareers.TryGetValue(session.ToString(), out var used))
            {
                used.Remove(id);
            }
    }
}
