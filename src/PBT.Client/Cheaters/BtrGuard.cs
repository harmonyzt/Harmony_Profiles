using EFT;
using HarmonyLib;

namespace PBT.Client.Cheaters;

// Keeps every bot, cheaters included, from treating the BTR as an enemy. Based on Dont Shoot The Bus by Chazut (MIT).
internal static class BtrGuard
{
    internal static void Install(Harmony h)
    {
        h.Patch(
            AccessTools.Method(typeof(BotsGroup), nameof(BotsGroup.IsPlayerEnemy)),
            prefix: new HarmonyMethod(typeof(BtrGuard), nameof(IsPlayerEnemy))
        );
        h.Patch(
            AccessTools.Method(typeof(BotsGroup), nameof(BotsGroup.AddEnemy)),
            prefix: new HarmonyMethod(typeof(BtrGuard), nameof(AddEnemy))
        );
    }

    internal static bool IsBtr(IPlayer? p) =>
        p?.AIData?.BotOwner?.Profile?.Info?.Settings?.Role == WildSpawnType.shooterBTR;

    private static bool Skip(BotsGroup group, IPlayer? p)
    {
        try
        {
            return group.InitialBotType == WildSpawnType.shooterBTR || IsBtr(p);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPlayerEnemy(BotsGroup __instance, IPlayer player, ref bool __result)
    {
        if (!Skip(__instance, player))
            return true;
        __result = false;
        return false;
    }

    private static bool AddEnemy(BotsGroup __instance, IPlayer person, ref bool __result)
    {
        if (!Skip(__instance, person))
            return true;
        __result = false;
        return false;
    }
}
