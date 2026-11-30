using HarmonyLib;
using System;
using UnityEngine;

namespace NhxModFixes.Fixes
{
    // When a creature dies, the game controlling it (Character.OnDeath, owner only) creates its death effects, among
    // them a ragdoll: a separate network object (Ragdoll) that lies there until its time runs out, then drops the loot
    // and disappears. EffectList.Create spawns it at its prefab's size (it copies the creature's scale only for effects
    // marked so), and Ragdoll.Setup gives it the star color and the level (used only by a ragdoll with its own
    // LevelEffects). So a creature made bigger shrinks to its prefab's size when it dies: by its stars, through the
    // game's LevelEffects (on its model) or Creature Level & Loot Control (which scales the creature's root, 10% per star
    // by default), or by the world (Character.Awake scales every creature outside dungeons by the "enemy speed and size"
    // world modifier, 110% with the Hard combat preset, and by the world level).
    // And CLLC adds an empty LevelEffects to the root of every creature that has none there, which Character.OnDeath
    // finds first (GetComponentInChildren) and reads the color from, so the corpse loses the star color as well.
    // With this, the game creating the corpse measures how much bigger the creature's model is than its prefab's, scales
    // the corpse by as much from the size the game gives a 0-star creature's corpse, and saves that scale in the corpse's
    // ZDO (the game's "scale" key); every game applies it when the corpse loads, so all players see the same size until
    // it disappears. When the LevelEffects the game read has no level setups, the star color is taken from the one that
    // has them, if the model shows it. Admin only, read when a creature dies and when a corpse loads.
    [HarmonyPatch]
    internal static class CorpseSize
    {
        private static bool _failed;
        private static bool _logged;

        // Called right after Ragdoll.Setup, on the game creating the corpse. Humanoid overrides it without calling the
        // base, so both are patched; players' corpses are left out.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Character), nameof(Character.OnRagdollCreated))]
        private static void CharacterRagdollCreated(Character __instance, Ragdoll ragdoll)
        {
            Setup(__instance, ragdoll);
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(Humanoid), nameof(Humanoid.OnRagdollCreated))]
        private static void HumanoidRagdollCreated(Humanoid __instance, Ragdoll ragdoll)
        {
            Setup(__instance, ragdoll);
        }

        // Every game applies the saved scale when the corpse loads: the one creating it before Setup (nothing saved
        // yet), the others when they get its ZDO, and again after it was unloaded. After the game's Awake, which scales
        // a corpse that has its own LevelEffects.
        [HarmonyPostfix]
        [HarmonyPatch(typeof(Ragdoll), nameof(Ragdoll.Awake))]
        private static void RagdollAwake(Ragdoll __instance)
        {
            if (!Plugin.KeepCorpseSize)
            {
                return;
            }
            ZNetView nview = __instance.m_nview;
            ZDO zdo = nview != null ? nview.GetZDO() : null;
            if (zdo == null)
            {
                return;
            }
            Vector3 scale = zdo.GetVec3(ZDOVars.s_scaleHash, Vector3.zero);
            if (scale != Vector3.zero)
            {
                __instance.transform.localScale = scale;
            }
        }

        private static void Setup(Character character, Ragdoll ragdoll)
        {
            if (!Plugin.KeepCorpseSize || _failed || ragdoll == null || character.IsPlayer())
            {
                return;
            }
            try
            {
                ZNetView nview = ragdoll.m_nview;
                ZNetView characterView = character.m_nview;
                if (nview == null || !nview.IsValid() || !nview.IsOwner() || characterView == null ||
                    !characterView.IsValid() || ZNetScene.instance == null)
                {
                    return;
                }
                ZDO zdo = nview.GetZDO();
                LevelEffects levelEffects = FindLevelEffects(character.transform);
                bool colored = SetColor(character, ragdoll, zdo, levelEffects);
                float factor = SetSize(character, ragdoll, zdo, levelEffects);
                if (!_logged && (colored || factor != 1f))
                {
                    _logged = true;
                    Plugin.Log.LogInfo(
                        $"A {character.GetLevel() - 1}-star {Utils.GetPrefabName(character.gameObject)}'s corpse kept the " +
                        $"creature's size, {factor:0.00} times the game's corpse" +
                        $"{(colored ? ", and its star color, which the game left out" : "")}. Only the first corpse is logged.");
                }
            }
            catch (Exception e)
            {
                _failed = true;
                Plugin.Log.LogWarning($"Keeping a corpse's size failed, so corpses shrink again until the game restarts: {e}");
            }
        }

        // The LevelEffects that changes the creature's look with its level: the first with level setups (not CLLC's
        // empty one). Inactive ones too, so that it's found in a prefab kept under an inactive parent (Jotunn's).
        private static LevelEffects FindLevelEffects(Transform root)
        {
            foreach (LevelEffects levelEffects in root.GetComponentsInChildren<LevelEffects>(true))
            {
                if (levelEffects.m_levelSetups != null && levelEffects.m_levelSetups.Count > 0)
                {
                    return levelEffects;
                }
            }
            return null;
        }

        // The star color, when the LevelEffects Character.OnDeath read has no level setups (CLLC's) and the model shows
        // the level's color (not with CLLC's "Visual indicators for level" off). Ragdoll.Setup's values, saved the same
        // way, so Ragdoll.Awake applies them on every game.
        private static bool SetColor(Character character, Ragdoll ragdoll, ZDO zdo, LevelEffects levelEffects)
        {
            LevelEffects read = character.GetComponentInChildren<LevelEffects>();
            int level = character.GetLevel();
            if (levelEffects == null || read == null || read == levelEffects || read.m_levelSetups.Count > 0 ||
                level < 2 || levelEffects.m_levelSetups.Count < level - 1)
            {
                return false;
            }
            LevelEffects.LevelSetup setup = levelEffects.m_levelSetups[level - 2];
            if (setup.m_hue == 0f && setup.m_saturation == 0f && setup.m_value == 0f)
            {
                return false;
            }
            Material material = levelEffects.m_mainRender != null ? levelEffects.m_mainRender.sharedMaterial : null;
            if (material != null && material.HasProperty("_Hue") &&
                (!Mathf.Approximately(material.GetFloat("_Hue"), setup.m_hue) ||
                 !Mathf.Approximately(material.GetFloat("_Saturation"), setup.m_saturation) ||
                 !Mathf.Approximately(material.GetFloat("_Value"), setup.m_value)))
            {
                return false;
            }
            zdo.Set(ZDOVars.s_hue, setup.m_hue);
            zdo.Set(ZDOVars.s_saturation, setup.m_saturation);
            zdo.Set(ZDOVars.s_value, setup.m_value);
            if (ragdoll.m_mainModel != null)
            {
                Material corpseMaterial = ragdoll.m_mainModel.material;
                corpseMaterial.SetFloat("_Hue", setup.m_hue);
                corpseMaterial.SetFloat("_Saturation", setup.m_saturation);
                corpseMaterial.SetFloat("_Value", setup.m_value);
            }
            return true;
        }

        // Returns how many times bigger than its 0-star size the corpse was made (1 when left to the game)
        private static float SetSize(Character character, Ragdoll ragdoll, ZDO zdo, LevelEffects levelEffects)
        {
            GameObject prefab = ZNetScene.instance.GetPrefab(character.m_nview.GetZDO().GetPrefab());
            if (prefab == null)
            {
                return 1f;
            }

            // The model's scale from the creature's root (CLLC's) through the transform its LevelEffects scales (the
            // game's), against the prefab's
            Transform model = character.transform;
            Transform prefabModel = prefab.transform;
            LevelEffects prefabLevelEffects = FindLevelEffects(prefab.transform);
            if (levelEffects != null && prefabLevelEffects != null)
            {
                model = levelEffects.transform;
                prefabModel = prefabLevelEffects.transform;
            }
            float prefabScale = ScaleFromRoot(prefabModel, prefab.transform);
            if (prefabScale <= 0f)
            {
                return 1f;
            }
            float factor = ScaleFromRoot(model, character.transform) / prefabScale;
            if (Mathf.Abs(factor - 1f) < 0.01f)
            {
                return 1f;
            }

            EffectList.EffectData effect = FindEffect(character.m_deathEffects, zdo.GetPrefab());
            if (effect == null)
            {
                return 1f;
            }
            Vector3 scale = ZeroStarScale(effect, prefab.transform) * factor;
            ragdoll.transform.localScale = scale;
            zdo.Set(ZDOVars.s_scaleHash, scale);
            return factor;
        }

        // The scales from a transform up to its creature's root, multiplied. The game and CLLC scale all three axes
        // alike, so one is enough.
        private static float ScaleFromRoot(Transform transform, Transform root)
        {
            float scale = 1f;
            for (Transform current = transform; current != null; current = current.parent)
            {
                scale *= current.localScale.y;
                if (current == root)
                {
                    break;
                }
            }
            return scale;
        }

        // The death effect the corpse was created from
        private static EffectList.EffectData FindEffect(EffectList effects, int prefabHash)
        {
            if (effects?.m_effectPrefabs == null)
            {
                return null;
            }
            foreach (EffectList.EffectData effect in effects.m_effectPrefabs)
            {
                if (effect != null && effect.m_prefab != null && effect.m_prefab.name.GetStableHashCode() == prefabHash)
                {
                    return effect;
                }
            }
            return null;
        }

        // The corpse's scale as EffectList.Create sets it for the creature's prefab (a 0-star creature), with the scale
        // Character.OnDeath passes (1)
        private static Vector3 ZeroStarScale(EffectList.EffectData effect, Transform prefab)
        {
            if (effect.m_scale)
            {
                return effect.m_inheritParentScale ? prefab.localScale : Vector3.one;
            }
            if (effect.m_multiplyParentVisualScale)
            {
                Transform visual = prefab.Find("Visual");
                if (visual != null)
                {
                    return Vector3.Scale(effect.m_prefab.transform.localScale, visual.localScale);
                }
            }
            if (effect.m_inheritParentScale)
            {
                return prefab.localScale;
            }
            return effect.m_prefab.transform.localScale;
        }
    }
}
