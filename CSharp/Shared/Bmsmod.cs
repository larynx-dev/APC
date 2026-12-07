using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs.Data;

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
            instance = null;
            friendlyFireSetting = null;
            warnedMissingSetting = false;
        }

        public void OnLoadCompleted() { }
        public void PreInitPatching() { }
        public void Initialize()
        {
            // LuaCs injects the service properties after the constructor, before this runs.
            instance = this;
        }

        // Injected by LuaCs (LightInject property injection: public, settable, registered service types).
        public IConfigService ConfigService { get; set; }
        public IPluginManagementService PluginManagementService { get; set; }

        // Declared in Config/Settings.xml; shown in the in-game mod settings menu.
        private const string FriendlyFireSettingName = "FriendlyFire";
        private static NFFHarmony instance;
        private static ISettingBase<bool> friendlyFireSetting;
        private static bool warnedMissingSetting;

        /// <summary>
        /// The "Friendly Fire" mod setting. When it can't be read, friendly fire stays off (the mod's default).
        /// </summary>
        internal static bool FriendlyFireEnabled
        {
            get
            {
                if (friendlyFireSetting == null || friendlyFireSetting.IsDisposed)
                {
                    friendlyFireSetting = instance?.FindBoolSetting(FriendlyFireSettingName);
                    if (friendlyFireSetting == null && instance != null && !warnedMissingSetting)
                    {
                        warnedMissingSetting = true;
                        Barotrauma.DebugConsole.AddWarning(
                            $"[Ammo Penetrate Corpse] Couldn't read the '{FriendlyFireSettingName}' setting; friendly fire stays off.");
                    }
                }
                return friendlyFireSetting?.Value ?? false;
            }
        }

        private ISettingBase<bool> FindBoolSetting(string name)
        {
            if (ConfigService == null || PluginManagementService == null) return null;
            if (!PluginManagementService.TryGetPackageForPlugin<NFFHarmony>(out ContentPackage package)) return null;
            return ConfigService.TryGetConfig(package, name, out ISettingBase<bool> setting) ? setting : null;
        }

        /// <summary>
        /// Which characters a projectile fired by <paramref name="shooter"/> flies through.
        /// Shared by the projectile collision patch and the bot line-of-fire check, so bots
        /// only hold fire for characters their shots would actually hit.
        /// </summary>
        internal static bool ProjectilePassesThrough(Character shooter, Character target)
        {
            // Dead monsters: projectiles fly through their corpses (return false to disable corpse penetration)
            if (target.IsDead && target.TeamID == CharacterTeamType.None) { return true; }

            // Live characters on the shooter's team, unless the "Friendly Fire" setting is on
            if (!target.IsDead && shooter.TeamID == target.TeamID && !FriendlyFireEnabled) { return true; }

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
        /// can pass through teammates, this swaps that one check in AIObjectiveCombat.Attack so it only counts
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
