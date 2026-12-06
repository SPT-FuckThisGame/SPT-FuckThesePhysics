using System;
using System.Reflection;
using BepInEx.Configuration;
using EFT;
using HarmonyLib;

namespace FuckThesePhysics
{
    // Keeps EFT's per-frame forced transform sync running after the local player's hands controller is gone.
    //
    // EFT runs with Physics.autoSyncTransforms off, and its only per-frame sync is Player.ArmsLateUpdate, which calls
    // PhysicsExtensions.Simulation.SyncTransforms() for IsYourPlayer only while _handsController != null. When the local player
    // dies holding an item and that item is looted from the corpse, Corpse.RemoveLootItem invokes Player.ReleaseHand, whose
    // method_118 destroys the controller and sets it to null; nothing creates a new one. From then on no PhysX pose follows its
    // transform for the rest of the raid, and bots' character controllers sink through the ground (docs/design.md §16).
    //
    // The prefix syncs in exactly the slot vanilla used while the controller existed. It only acts when the controller is
    // already null, so the original's own sync branch cannot run in the same call (no double sync). The original still runs.
    internal static class PostDeathSyncRestore
    {
        static Harmony harmony;
        static ConfigEntry<bool> restoreSetting;
        static ConfigEntry<bool> logSetting;
        static AccessTools.FieldRef<Player, Player.AbstractHandsController> handsControllerRef;
        static Player loggedPlayer;
        static bool failed;

        internal static void Install(string harmonyId, ConfigEntry<bool> restoreEnabled, ConfigEntry<bool> logEnabled)
        {
            try
            {
                if (harmony != null) return;
                if (restoreEnabled == null || logEnabled == null)
                {
                    Plugin.Log?.LogWarning("Post-death sync restore: no config entries supplied; skipping patching.");
                    return;
                }

                // Resolve every target first; any miss means vanilla behaviour (nothing is patched).
                MethodBase armsLateUpdate = AccessTools.Method(typeof(Player), nameof(Player.ArmsLateUpdate), new[] { typeof(float) })
                    ?? throw new MissingMethodException("EFT.Player.ArmsLateUpdate(float) not found");
                FieldInfo field = AccessTools.Field(typeof(Player), "_handsController")
                    ?? throw new MissingFieldException("EFT.Player._handsController (AbstractHandsController) not found");
                if (field.FieldType != typeof(Player.AbstractHandsController))
                    throw new MissingFieldException("EFT.Player._handsController is " + field.FieldType + ", expected AbstractHandsController");

                handsControllerRef = AccessTools.FieldRefAccess<Player, Player.AbstractHandsController>(field);
                restoreSetting = restoreEnabled;
                logSetting = logEnabled;
                loggedPlayer = null;
                failed = false;

                var instance = new Harmony(harmonyId);
                instance.Patch(armsLateUpdate, prefix: new HarmonyMethod(typeof(PostDeathSyncRestore), nameof(ArmsLateUpdatePrefix)));
                harmony = instance;
                Plugin.Log?.LogInfo("Post-death sync restore installed (setting " + (restoreEnabled.Value ? "on" : "off") + ").");
            }
            catch (Exception error)
            {
                Plugin.Log?.LogWarning("Post-death sync restore: install failed, running vanilla: " + error);
            }
        }

        // Removes this class's patches: its Harmony id is its own.
        internal static void Uninstall()
        {
            var instance = harmony;
            harmony = null;
            loggedPlayer = null;
            if (instance == null) return;
            try { instance.UnpatchSelf(); }
            catch (Exception error) { Plugin.Log?.LogWarning("Post-death sync restore unpatch failed: " + error.Message); }
        }

        // Non-skipping prefix: runs before the original so the null test sees the same controller state as vanilla's guard.
        static void ArmsLateUpdatePrefix(Player __instance, bool __runOriginal)
        {
            if (!__runOriginal || failed || !restoreSetting.Value) return;
            try
            {
                if (!__instance.IsYourPlayer) return;
                // Unity null, the same test as vanilla's guard: a destroyed controller counts as gone.
                if (handsControllerRef(__instance) != null) return;
                PhysicsExtensions.Simulation.SyncTransforms();
                if (logSetting.Value && !ReferenceEquals(loggedPlayer, __instance))
                {
                    loggedPlayer = __instance;
                    Plugin.Log?.LogInfo("Post-death sync restore: local player's hands controller is gone; keeping the per-frame transform sync running.");
                }
            }
            catch (Exception error)
            {
                failed = true;
                Plugin.Log?.LogError("Post-death sync restore disabled until restart: " + error);
            }
        }
    }
}
