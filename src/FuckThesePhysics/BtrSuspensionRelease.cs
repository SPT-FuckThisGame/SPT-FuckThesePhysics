using System;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace FuckThesePhysics
{
    // Releases the BTR suspension body from EFT's physics registry (PhysicsExtensions.UpdateController._rigidbodies) when
    // the BTR parks.
    //
    // VehicleSuspension.SuspensionOn registers parentBody through SupportRigidbody every time the BTR departs, and
    // SuspensionOff (BTR stopped: body made kinematic, gravity off, springs deactivated) never unregisters it. The entries
    // pile up and keep Physics.Simulate running for the rest of the raid, parked or not (docs/research/btr-suspension.md).
    // After SuspensionOff the body is kinematic and nothing simulates it; the next SuspensionOn registers it again.
    //
    // Only calls EFT's own UpdateController.UnsupportRigidbody. Never touches the body, joint, springs or physics settings.
    //
    // Optionally (BTR / SkipSuspension) it also skips VehicleSuspension.SuspensionOn entirely, which is what EFT does on
    // Streets (EnableSuspensionCoroutine returns early there): the springs stay inactive and the body stays kinematic and
    // unregistered, so a driving BTR no longer keeps Physics.Simulate running. The visible BTR's pose comes from the synced
    // spline vehicle, not from this body; only the sprung bob/settle on bumps is lost.
    internal static class BtrSuspensionRelease
    {
        static Harmony harmony;
        static MethodBase target;
        static MethodInfo patch;
        static MethodBase skipTarget;
        static MethodInfo skipPatch;
        static ConfigEntry<bool> releaseSetting;
        static ConfigEntry<bool> skipSetting;
        static bool failureLogged;

        internal static void Install(string harmonyId, ConfigEntry<bool> releaseEnabled, ConfigEntry<bool> skipEnabled)
        {
            try
            {
                if (harmony != null) return;
                MethodBase suspensionOff = AccessTools.Method(typeof(VehicleSuspension), nameof(VehicleSuspension.SuspensionOff), Type.EmptyTypes);
                if (suspensionOff == null)
                {
                    Plugin.Log?.LogWarning("BTR suspension release: VehicleSuspension.SuspensionOff() not found; skipping patching (vanilla behaviour).");
                    return;
                }
                MethodBase suspensionOn = AccessTools.Method(typeof(VehicleSuspension), nameof(VehicleSuspension.SuspensionOn), Type.EmptyTypes);

                releaseSetting = releaseEnabled;
                skipSetting = skipEnabled;
                var instance = new Harmony(harmonyId);
                MethodInfo postfix = AccessTools.Method(typeof(BtrSuspensionRelease), nameof(SuspensionOffPostfix));
                instance.Patch(suspensionOff, postfix: new HarmonyMethod(postfix));
                harmony = instance;
                target = suspensionOff;
                patch = postfix;
                if (suspensionOn == null)
                    Plugin.Log?.LogWarning("BTR suspension skip: VehicleSuspension.SuspensionOn() not found; the suspension runs as vanilla.");
                else
                {
                    // Skipping prefix on purpose: replacing SuspensionOn with nothing is the Streets behaviour.
                    MethodInfo prefix = AccessTools.Method(typeof(BtrSuspensionRelease), nameof(SuspensionOnPrefix));
                    instance.Patch(suspensionOn, prefix: new HarmonyMethod(prefix));
                    skipTarget = suspensionOn;
                    skipPatch = prefix;
                }
                Plugin.Log?.LogInfo("BTR suspension release installed (release " + (releaseEnabled.Value ? "on" : "off")
                    + ", skip suspension " + (skipEnabled.Value ? "on" : "off") + ").");
            }
            catch (Exception error)
            {
                Plugin.Log?.LogWarning("BTR suspension release: install failed, running vanilla: " + error);
            }
        }

        // Removes only this class's patch: the Harmony owner id is shared with the other patch classes.
        internal static void Uninstall()
        {
            var instance = harmony;
            harmony = null;
            if (instance == null) return;
            try
            {
                instance.Unpatch(target, patch);
                if (skipTarget != null) instance.Unpatch(skipTarget, skipPatch);
            }
            catch (Exception error) { Plugin.Log?.LogWarning("BTR suspension release unpatch failed: " + error.Message); }
        }

        // Runs once per BTR departure. False skips SuspensionOn; anything going wrong runs vanilla.
        static bool SuspensionOnPrefix()
        {
            try { return !skipSetting.Value; }
            catch { return true; }
        }

        // SuspensionOff runs once per BTR stop, so this path is rare; it still allocates only for the log line.
        static void SuspensionOffPostfix(VehicleSuspension __instance)
        {
            try
            {
                if (!releaseSetting.Value) return;
                Rigidbody rb = __instance.parentBody;
                if (rb == null) return;

                // Support never deduplicates and Unsupport removes only the first match, so count and remove every entry.
                var registry = PhysicsExtensions.UpdateController._rigidbodies;
                int matches = 0;
                for (int i = 0; i < registry.Count; i++)
                    if (registry[i].rigidbody == rb) matches++;
                if (matches == 0) return;

                for (int i = 0; i < matches; i++)
                    PhysicsExtensions.UpdateController.UnsupportRigidbody(rb);

                Plugin.Log?.LogInfo("BTR suspension release pos=" + rb.position.ToString("F1")
                    + " removed=" + matches
                    + " remainingRegistry=" + PhysicsExtensions.UpdateController._rigidbodies.Count
                    + " simulationEnabled=" + PhysicsExtensions.Simulation.UpdateEnabled);
            }
            catch (Exception error)
            {
                if (failureLogged) return;
                failureLogged = true;
                Plugin.Log?.LogWarning("BTR suspension release: SuspensionOff postfix failed (logged once): " + error);
            }
        }
    }
}
