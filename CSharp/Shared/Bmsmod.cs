using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Barotrauma;
using Barotrauma.Items.Components;

namespace NFF_Harmony
{
    partial class NFFHarmony : IAssemblyPlugin
    {
        private const bool debug = false;
        private const string harmony_id = "com.NFF.Harmony";
        private readonly Harmony harmony;

        public NFFHarmony()
        {
            harmony = new Harmony(harmony_id);
            harmony.PatchAll(Assembly.GetExecutingAssembly());

            if (debug)
            {
                Barotrauma.DebugConsole.AddWarning("Loaded NFFHarmony");
            }
        }

        public void Dispose()
        {
            harmony.UnpatchSelf();
        }

        public void OnLoadCompleted() { }
        public void PreInitPatching() { }
        public void Initialize() { }

        /// <summary>
        /// Which characters a projectile fired by <paramref name="shooter"/> flies through.
        /// Shared by the projectile collision patch and the bot line-of-fire check, so bots
        /// only hold fire for characters their shots would actually hit.
        /// </summary>
        internal static bool ProjectilePassesThrough(Character shooter, Character target)
        {
            // Dead monsters: projectiles fly through their corpses (return false to disable corpse penetration)
            if (target.IsDead && target.TeamID == CharacterTeamType.None) { return true; }

            // Live characters on the shooter's team: no friendly fire (return false to enable friendly fire)
            if (!target.IsDead && shooter.TeamID == target.TeamID) { return true; }

            // Defense bots are treated as crew (return false to be able to shoot them)
            if (target.SpeciesName.Value.Equals("defensebot", StringComparison.OrdinalIgnoreCase)) { return true; }

            return false;
        }

        [HarmonyPatch(typeof(Projectile), nameof(Projectile.ShouldIgnoreCharacterCollision))]
        public static class Patch_ShouldIgnoreCharacterCollision
        {
            static void Postfix(ref bool __result, Projectile __instance, Character character)
            {
                if (__result || __instance?.User == null || character == null) return;

                if (ProjectilePassesThrough(__instance.User, character))
                {
                    __result = true;
                }
            }
        }

        /// <summary>
        /// Vanilla bots won't fire while a friendly character is in the line of fire. Since our projectiles
        /// pass through teammates, this swaps that one check in AIObjectiveCombat.Attack so it only counts
        /// characters the shot would actually hit. The rest of Attack stays vanilla, so it keeps working
        /// when the game changes that method.
        /// </summary>
        [HarmonyPatch(typeof(AIObjectiveCombat), nameof(AIObjectiveCombat.Attack))]
        public static class Patch_Attack
        {
            private static readonly MethodInfo isFriendly = AccessTools.Method(
                typeof(HumanAIController), nameof(HumanAIController.IsFriendly), new[] { typeof(Character), typeof(bool) });

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var codes = instructions.ToList();
                int replaced = 0;

                if (isFriendly != null)
                {
                    MethodInfo blocksLineOfFire = AccessTools.Method(typeof(Patch_Attack), nameof(BlocksLineOfFire));
                    foreach (CodeInstruction code in codes)
                    {
                        if (!code.Calls(isFriendly)) continue;
                        // Stack is (HumanAIController, Character, bool) for both the instance call and our static helper.
                        code.opcode = OpCodes.Call;
                        code.operand = blocksLineOfFire;
                        replaced++;
                    }
                }

                if (replaced == 0)
                {
                    Barotrauma.DebugConsole.AddWarning(
                        "[Ammo Penetrate Corpse] Couldn't find the friendly line-of-fire check in AIObjectiveCombat.Attack. " +
                        "Bots will hold fire when teammates are in the way (vanilla behavior).");
                }

                return codes;
            }

            static bool BlocksLineOfFire(HumanAIController controller, Character other, bool onlySameTeam)
            {
                if (!controller.IsFriendly(other, onlySameTeam)) return false;

                Character shooter = controller.Character;
                return shooter == null || !ProjectilePassesThrough(shooter, other);
            }
        }
    }
}
