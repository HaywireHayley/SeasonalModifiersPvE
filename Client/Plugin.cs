using System;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using EFT;
using EFT.SeasonalPerks;
using EFT.UI;
using HarmonyLib;
using Il2CppSystem.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using Button = UnityEngine.UI.Button;
using Graphic = UnityEngine.UI.Graphic;
using Image = UnityEngine.UI.Image;
using Selectable = UnityEngine.UI.Selectable;

namespace SeasonalModifiersPvE.Client;

/// Tarkov only offers the seasonal modifier picker, and only submits its picks, in seasonal mode.
/// These patches lift both checks so PvE characters get it too.
[BepInPlugin(Guid, "HaywireHayley-SeasonalModifiersPvE", "0.7.0")]
public class Plugin : BasePlugin
{
    private const string Guid = "com.haywirehayley.seasonalmodifierspve";
    internal static ManualLogSource Logger = null!;

    public override void Load()
    {
        Logger = Log;
        PointRules.Load(Config);
        var harmony = new Harmony(Guid);
        harmony.PatchAll(typeof(RememberPicksPatch));
        harmony.PatchAll(typeof(SubmitPicksPatch));
        harmony.PatchAll(typeof(CommonPagePatch));
        harmony.PatchAll(typeof(CommonRowPatch));
        harmony.PatchAll(typeof(PointBalancePatch));
        harmony.PatchAll(typeof(PointLabelPatch));
        if (ShowPickerPatch.Apply(NativeLibrary.Load("GameAssembly")))
        {
            Log.LogInfo("Modifier picker enabled for PvE character creation");
        }
        else
        {
            Log.LogError("Could not find the picker check in this game version, so the picker will not appear");
        }
    }
}

/// The creation screen shows the picker when the game mode equals 2 (seasonal). The compiler inlined that
/// comparison into the screen's Show code, where Harmony cannot reach it, so this edits the compared value
/// to 1 (PvE) in memory. The game's files are not changed.
public static unsafe class ShowPickerPatch
{
    // cmp dword ptr [rax+10h], 2; sete al; ... followed by enough context to identify the picker check.
    private const int ModeOffset = 3;
    private const byte Seasonal = 2;
    private const byte Pve = 1;
    private const uint ExecuteReadWrite = 0x40;

    // Inlined in Show: the result is stored in the screen's _seasonalPerksEnabled field (offset 108h).
    private static readonly byte[] InlinedCheck =
    [
        0x83, 0x78, 0x10, Seasonal, 0x0F, 0x94, 0xC0, 0xEB, 0x02, 0x32, 0xC0, 0x41, 0x88, 0x87, 0x08, 0x01, 0x00, 0x00,
    ];

    /// Returns false, changing nothing, unless the check is found exactly once.
    public static bool Apply(IntPtr module)
    {
        var match = FindOnly(module, InlinedCheck);
        if (match == null)
        {
            return false;
        }

        var mode = match + ModeOffset;
        if (!VirtualProtect((IntPtr)mode, 1, ExecuteReadWrite, out var previous))
        {
            return false;
        }

        *mode = Pve;
        VirtualProtect((IntPtr)mode, 1, previous, out _);
        FlushInstructionCache(new IntPtr(-1), (IntPtr)mode, 1);
        return true;
    }

    private static byte* FindOnly(IntPtr module, byte[] pattern)
    {
        const uint executable = 0x20000000;
        var image = (byte*)module;
        var header = image + *(int*)(image + 0x3C);
        var sectionCount = *(ushort*)(header + 6);
        var sections = header + 24 + *(ushort*)(header + 20);
        byte* found = null;
        for (var i = 0; i < sectionCount; i++)
        {
            var section = sections + i * 40;
            if ((*(uint*)(section + 36) & executable) == 0)
            {
                continue;
            }

            var code = image + *(uint*)(section + 12);
            var remaining = new ReadOnlySpan<byte>(code, *(int*)(section + 8));
            for (int index; (index = remaining.IndexOf(pattern)) >= 0; )
            {
                if (found != null)
                {
                    return null;
                }

                code += index;
                found = code;
                code++;
                remaining = remaining[(index + 1)..];
            }
        }

        return found;
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr address, nuint size, uint protection, out uint previous);

    [DllImport("kernel32")]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, nuint size);
}

[HarmonyPatch]
public static class RememberPicksPatch
{
    internal static HashSet<MongoID>? Picks;

    public static MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(typeof(CreateProfileOperation), nameof(CreateProfileOperation.CreateProfile));

    public static void Prefix(CreateProfileOperation.PreliminaryProfileData preliminaryProfile)
    {
        Picks = preliminaryProfile.SelectedPerkIds;
    }
}

[HarmonyPatch]
public static class SubmitPicksPatch
{
    public static MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(typeof(ClientBackendSession), nameof(ClientBackendSession.CreateProfile));

    public static void Prefix(ref IReadOnlyCollection<MongoID>? selectedPerkIds)
    {
        if (selectedPerkIds != null || RememberPicksPatch.Picks == null)
        {
            return;
        }

        CommonToggles.AddTo(RememberPicksPatch.Picks);
        Plugin.Logger.LogInfo($"Submitting {RememberPicksPatch.Picks.Count} modifiers");
        selectedPerkIds = RememberPicksPatch.Picks.Cast<IReadOnlyCollection<MongoID>>();
    }
}

/// The player's on/off choices for the common modifiers. All start on, as in the real season.
public static class CommonToggles
{
    private static readonly System.Collections.Generic.Dictionary<string, (MongoID Id, bool On)> Choices = new();

    public static bool IsOn(CommonPerk perk)
    {
        var key = perk.Id.ToString();
        if (!Choices.TryGetValue(key, out var choice))
        {
            Choices[key] = choice = (perk.Id, true);
        }

        return choice.On;
    }

    public static void Flip(CommonPerk perk)
    {
        Choices[perk.Id.ToString()] = (perk.Id, !IsOn(perk));
    }

    /// Removes as well as adds, because a failed creation can be retried with the same set.
    public static void AddTo(HashSet<MongoID> picks)
    {
        foreach (var (id, on) in Choices.Values)
        {
            if (on)
            {
                picks.Add(id);
            }
            else
            {
                picks.Remove(id);
            }
        }
    }
}

[HarmonyPatch]
public static class CommonPagePatch
{
    /// The same row view is reused by the read-only list in the character screen, which must stay read-only.
    internal static bool IsDrawing;

    public static MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(
            typeof(SeasonalCommonPerksState),
            nameof(SeasonalCommonPerksState.RefreshTextsAndViews)
        );

    public static void Prefix()
    {
        IsDrawing = true;
    }

    public static void Postfix(SeasonalCommonPerksState __instance)
    {
        __instance._description.text = "Click a modifier to turn it on or off for this character.";
    }

    public static void Finalizer()
    {
        IsDrawing = false;
    }
}

[HarmonyPatch]
public static class CommonRowPatch
{
    private const float OffAlpha = 0.35f;

    public static MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(typeof(SeasonalCommonPerkView), nameof(SeasonalCommonPerkView.Show));

    public static void Postfix(SeasonalCommonPerkView __instance, CommonPerk perk)
    {
        if (!CommonPagePatch.IsDrawing)
        {
            return;
        }

        var row = __instance.gameObject;
        var name = __instance._name.text;
        var canvasGroup = GetOrAdd<CanvasGroup>(row);
        void Draw()
        {
            var on = CommonToggles.IsOn(perk);
            canvasGroup.alpha = on ? 1f : OffAlpha;
            __instance._name.text = on ? $"{name}  [ON]" : $"{name}  [OFF]";
        }

        // Clicks only reach a row that has something to hit, so give it an invisible background if needed.
        var graphic = row.GetComponent<Graphic>();
        if (graphic == null)
        {
            graphic = row.AddComponent<Image>();
            graphic.color = Color.clear;
        }

        graphic.raycastTarget = true;
        var button = GetOrAdd<Button>(row);
        button.transition = Selectable.Transition.None;
        button.onClick.RemoveAllListeners();
        button.onClick.AddListener(
            (UnityAction)(Action)(
                () =>
                {
                    CommonToggles.Flip(perk);
                    Draw();
                }
            )
        );
        Draw();
    }

    private static T GetOrAdd<T>(GameObject target)
        where T : Component
    {
        var existing = target.GetComponent<T>();
        return existing != null ? existing : target.AddComponent<T>();
    }
}

/// The player's settings for the picker's point system. Both are off by default, as in the real season.
public static class PointRules
{
    private static ConfigEntry<bool> noPointCosts = null!;
    private static ConfigEntry<int> extraPoints = null!;

    public static void Load(ConfigFile config)
    {
        noPointCosts = config.Bind(
            "Points",
            "NoPointCosts",
            false,
            "Positive modifiers cost no points, so you can pick as many as you like."
        );
        extraPoints = config.Bind(
            "Points",
            "ExtraPoints",
            0,
            new ConfigDescription(
                "Points you start with, on top of those from negative modifiers.",
                new AcceptableValueRange<int>(0, 200)
            )
        );
    }

    public static bool ChangesBalance => noPointCosts.Value || extraPoints.Value > 0;

    /// Positive modifiers have negative points: their cost.
    public static bool IsFree(PersonalPerk perk) => noPointCosts.Value && perk.Points < 0;

    public static int Balance(List<PersonalPerk> selected)
    {
        var balance = extraPoints.Value;
        for (var i = 0; i < selected.Count; i++)
        {
            balance += IsFree(selected[i]) ? 0 : selected[i].Points;
        }

        return balance;
    }
}

/// The screen works out the balance, shows it, and allows continuing when it is not negative.
/// This repeats those three steps with the player's settings applied.
[HarmonyPatch]
public static class PointBalancePatch
{
    public static MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(
            typeof(SeasonalPersonalPerksState),
            nameof(SeasonalPersonalPerksState.RecalculatePoints)
        );

    public static void Postfix(SeasonalPersonalPerksState __instance)
    {
        if (!PointRules.ChangesBalance)
        {
            return;
        }

        var balance = PointRules.Balance(__instance._selectedPerks);
        __instance._pointsBalance = balance;
        __instance._points.text = balance > 0 ? $"+{balance}" : balance.ToString();
        __instance._points.color =
            balance >= 0 ? SeasonalPersonalPerksState.GoodColor : SeasonalPersonalPerksState.BadColor;
        __instance.StateReady = balance >= 0;
    }
}

[HarmonyPatch]
public static class PointLabelPatch
{
    public static MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(typeof(SeasonalPersonalPerkView), nameof(SeasonalPersonalPerkView.ShowPerk));

    public static void Postfix(SeasonalPersonalPerkView __instance, PersonalPerk perk)
    {
        if (PointRules.IsFree(perk))
        {
            __instance._points.text = "0";
        }
    }
}
