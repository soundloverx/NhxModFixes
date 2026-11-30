using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using System;
using System.Reflection;
using UnityEngine;

namespace NhxModFixes.Fixes
{
    // A swimming character floats at Character.m_swimDepth below the water's surface: Character.UpdateSwimming pulls
    // it toward that depth, at up to 10 m/s once 2 m below it (accelerating by 50 m/s²) or 1 m above it (30 m/s²).
    // VikingsDoSwim 1.4.2 replaces UpdateSwimming for players (the same pull, its own swim speed) and dives by changing
    // that depth. In its prefix on Character.CustomFixedUpdate, while its dive key is held in water, off the ground,
    // swimming and outside sunken crypts: looking down (look direction's y under -0.25) adds y² / 4 to the depth, at
    // most 0.025 per physics step, about 1.25 m/s however fast the player swims; looking up (over 0.15) takes as much
    // off, down to 1.5; in between it stays. Deeper than 2.2 it also swims along the look direction, but its swimming
    // pushes the body only sideways (it zeroes the force's y), so going down is left to that 1.25 m/s. Its ascend key
    // sets the depth back to 1.5 at once (Player.Update prefix), and so does touching the bottom (its CustomFixedUpdate
    // prefix, on the ground), so the pull lifts the player at up to 10 m/s.
    // With "Dive at swim speed", the depth its look rule changes is moved instead at its swim speed (its own formula:
    // skill, its max swim speed, sprint, its diving slowdown, encumbrance, status effects) times the look direction's
    // y, so the player dives and comes back up along where they look, never more than 1 m below where they are (which
    // the pull keeps up with). With "Rise at swim speed", the local player rises no faster than that swim speed, and at
    // least 4 m/s. Only the local player's game runs these, for its own player. Skipped without VikingsDoSwim.
    [HarmonyPatch]
    internal static class DivingSpeed
    {
        private const string VikingsDoSwimGuid = "blacks7ar.VikingsDoSwim";
        private const float MinRiseSpeed = 4f;

        // VikingsDoSwim's values
        private const float LookDown = -0.25f;
        private const float LookUp = 0.15f;
        private const float SurfaceDepth = 1.5f;
        private const float DivingDepth = 2.2f;
        private const float DivingSlowdown = 1.4f;
        private const string SunkenCrypt = "SunkenCrypt";

        private static ConfigEntry<KeyCode> _diveKey;
        private static ConfigEntry<float> _maxSwimSpeed;
        private static FieldInfo _sprintHeld;
        private static FieldInfo _isDiving;
        private static FieldInfo _envName;
        private static bool _found;
        private static bool _failed;
        private static float _depthBefore;
        private static bool _loggedDive;
        private static bool _loggedRise;

        // VikingsDoSwim loads first when it's installed (a soft dependency of the plugin)
        private static bool Prepare()
        {
            if (_found)
            {
                return true;
            }
            if (!Chainloader.PluginInfos.TryGetValue(VikingsDoSwimGuid, out PluginInfo plugin) || plugin.Instance == null)
            {
                return false;
            }

            Type type = plugin.Instance.GetType();
            _diveKey = AccessTools.Field(type, "_diveHotkey")?.GetValue(null) as ConfigEntry<KeyCode>;
            _maxSwimSpeed = AccessTools.Field(type, "_maxSwimSpeed")?.GetValue(null) as ConfigEntry<float>;
            _sprintHeld = AccessTools.Field(type, "_SprintKeyHeld");
            _isDiving = AccessTools.Field(type, "_IsDiving");
            _envName = AccessTools.Field(type, "_EnvName");
            if (_diveKey == null || _maxSwimSpeed == null || _sprintHeld?.FieldType != typeof(bool) ||
                _isDiving?.FieldType != typeof(bool) || _envName?.FieldType != typeof(string))
            {
                Plugin.Log.LogWarning("VikingsDoSwim's diving wasn't found (a new version?), so diving and rising keep its speeds.");
                return false;
            }
            _found = true;
            return true;
        }

        // Before VikingsDoSwim's prefix (default priority) changes the depth
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(Character), nameof(Character.CustomFixedUpdate))]
        private static void BeforeDiving(Character __instance)
        {
            if (ReferenceEquals(__instance, Player.m_localPlayer))
            {
                _depthBefore = __instance.m_swimDepth;
            }
        }

        // After it, before the game's step uses the depth
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        [HarmonyPatch(typeof(Character), nameof(Character.CustomFixedUpdate))]
        private static void AfterDiving(Character __instance, float dt)
        {
            if (!Plugin.DiveAtSwimSpeed || _failed || !ReferenceEquals(__instance, Player.m_localPlayer))
            {
                return;
            }
            try
            {
                Player player = (Player)__instance;
                // The key VikingsDoSwim reads with Unity's Input.GetKey, through the game's input system
                if (!ZInput.GetKey(_diveKey.Value, false) || !player.InWater() || player.IsOnGround() || !player.IsSwimming() ||
                    (string)_envName.GetValue(null) == SunkenCrypt)
                {
                    return;
                }

                float look = player.m_lookDir.y;
                float depth = _depthBefore;
                float speed = SwimSpeed(player);
                if (look < LookDown)
                {
                    // Not more than 1 m below the player, where the pull goes down at its full 10 m/s
                    float playerDepth = player.m_waterLevel - player.transform.position.y;
                    depth = Mathf.Min(depth - look * speed * dt, Mathf.Max(depth, playerDepth + 1f));
                }
                else if (look > LookUp)
                {
                    depth = Mathf.Max(SurfaceDepth, depth - look * speed * dt);
                }
                player.m_swimDepth = depth;

                if (!_loggedDive && look < LookDown && depth > DivingDepth)
                {
                    _loggedDive = true;
                    Plugin.Log.LogInfo(
                        $"Diving at swim speed: {speed:0.0} m/s, {-look * speed:0.0} m/s down (VikingsDoSwim's: 1.25 m/s at " +
                        "most). Only the first dive is logged.");
                }
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        // VikingsDoSwim's swimming skips the game's UpdateSwimming for players; postfixes still run
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Character), nameof(Character.UpdateSwimming))]
        private static void AfterSwimming(Character __instance)
        {
            if (!Plugin.RiseAtSwimSpeed || _failed || !ReferenceEquals(__instance, Player.m_localPlayer))
            {
                return;
            }
            try
            {
                Rigidbody body = __instance.m_body;
                Vector3 velocity = body.linearVelocity;
                if (velocity.y <= MinRiseSpeed)
                {
                    return;
                }
                float max = Mathf.Max(MinRiseSpeed, SwimSpeed((Player)__instance));
                if (velocity.y <= max)
                {
                    return;
                }
                if (!_loggedRise)
                {
                    _loggedRise = true;
                    Plugin.Log.LogInfo(
                        $"Rising at swim speed: {max:0.0} m/s instead of {velocity.y:0.0} m/s (the pull to the surface: up to 10 m/s). " +
                        "Only the first rise is logged.");
                }
                velocity.y = max;
                body.linearVelocity = velocity;
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        // VikingsDoSwim's swim speed (its UpdateSwimming), which it swims along the look direction at
        private static float SwimSpeed(Player player)
        {
            float skill = player.m_skills.GetSkillFactor(Skills.SkillType.Swim);
            float speed = (player.m_swimSpeed + (_maxSwimSpeed.Value - 1f) * skill) * player.GetAttackSpeedFactorMovement() *
                          Mathf.Lerp(1f, 1.5f, skill);
            bool encumbered = player.IsEncumbered();
            if ((bool)_sprintHeld.GetValue(null) && player.HaveStamina() && !encumbered)
            {
                speed *= 2f;
            }
            if ((bool)_isDiving.GetValue(null) && player.m_swimDepth > DivingDepth && !encumbered)
            {
                speed /= DivingSlowdown;
            }
            if (encumbered)
            {
                speed *= 0.3f;
            }
            if (player.InMinorAction())
            {
                speed = 0f;
            }
            player.m_seman.ApplyStatusEffectSpeedMods(ref speed, player.m_moveDir);
            return speed;
        }

        private static void Fail(Exception e)
        {
            _failed = true;
            Plugin.Log.LogWarning($"Diving and rising at swim speed failed, so they keep VikingsDoSwim's speeds until the game restarts: {e}");
        }
    }
}
