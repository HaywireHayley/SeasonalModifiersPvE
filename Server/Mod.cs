using System.Reflection;
using System.Text.Json;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Eft.Seasons;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Services.Commerce;

namespace SeasonalModifiersPvE;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.haywirehayley.seasonalmodifierspve";
    public string Name { get; init; } = "SeasonalModifiersPvE";
    public string Author { get; init; } = "HaywireHayley";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("0.6.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~5.0.0");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/HaywireHayley/SeasonalModifiersPvE";
    public string License { get; init; } = "MIT";
}

[Injectable(InjectionType.Singleton, OnLoadOrder.PostLoad + 1)]
public class ModifierLoader(
    ISptLogger<ModifierLoader> logger,
    SaveServer saveServer,
    SeasonTable seasonTable,
    TemplateTable templateTable,
    MailSendService mailSendService,
    HideoutTable hideoutTable,
    BotTable botTable,
    BotConfig botConfig,
    HttpResponseUtil httpResponseUtil,
    HandbookHelper handbookHelper
) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        Modifiers.Logger = logger;
        Modifiers.SaveServer = saveServer;
        Modifiers.Perks = seasonTable.Perks;
        Modifiers.Items = templateTable.Items;
        Modifiers.Mail = mailSendService;
        new CreateProfilePatch().Enable();
        Effects.Hideout = hideoutTable;
        Effects.Http = httpResponseUtil;
        Effects.Handbook = handbookHelper;
        BlackDivision.Register(botTable, botConfig);
        Effects.EnablePatches();
        logger.Info("[SeasonalModifiers] Active: picks made at PvE character creation will be saved");
        return Task.CompletedTask;
    }
}

internal static class Modifiers
{
    private const string PerkIdsKey = "seasonalPerkIds";
    private const double ProgressPerLevel = 100;
    private const long MailStorageSeconds = 30 * 24 * 60 * 60;
    public static readonly MongoId KappaProtocol = new("69ce64fe6e199f4bbe0ab1a1");
    private static readonly MongoId KappaContainer = new("5c093ca986f7740a1867ab12");

    public static ISptLogger<ModifierLoader> Logger = null!;
    public static SaveServer SaveServer = null!;
    public static SeasonalPerksResponse Perks = null!;
    public static Dictionary<MongoId, TemplateItem> Items = null!;
    public static MailSendService Mail = null!;

    public static async ValueTask<string> SaveAfter(
        ValueTask<string> creation,
        ProfileCreateRequestData request,
        MongoId sessionId
    )
    {
        var result = await creation;
        var picks = ReadPicks(request);
        if (picks is null)
        {
            Logger.Warning(
                "[SeasonalModifiers] The game sent no modifier picks, so this character has none. Is the client plugin installed?"
            );
            return result;
        }

        var pmc = SaveServer.GetProfile(sessionId).CharacterData!.PmcData!;
        // The client builds common and personal perks from this one list.
        pmc.SeasonalPerks = picks.Select(x => x.Id).ToList();
        RollItemPerks(pmc, picks);
        foreach (var effect in picks.SelectMany(x => x.Effects ?? []).Where(x => x.EffectId == "skill_level_preset"))
        {
            RaiseSkills(pmc, effect);
        }

        if (picks.Any(x => x.Id == KappaProtocol))
        {
            Mail.SendSystemMessageToPlayer(
                sessionId,
                "Kappa Protocol",
                [new Item { Id = new MongoId(), Template = KappaContainer }],
                MailStorageSeconds
            );
        }

        // A new character always gets its first payment straight away, also after a prestige.
        StreetTax.PayIfDue(sessionId, newCharacter: true);
        await SaveServer.SaveProfileAsync(sessionId, CancellationToken.None);
        Logger.Info($"[SeasonalModifiers] Saved {picks.Count} modifiers");
        return result;
    }

    /// The server's request model has no perk field, so the picks arrive as unmapped JSON.
    /// Null means the client sent none at all, as opposed to the player picking nothing.
    private static List<SeasonalPerk>? ReadPicks(ProfileCreateRequestData request)
    {
        if (
            request.ExtensionData?.TryGetValue(PerkIdsKey, out var raw) != true
            || raw is not JsonElement { ValueKind: JsonValueKind.Array } array
        )
        {
            return null;
        }

        var known = (Perks.Common ?? []).Concat(Perks.Personal ?? []).ToList();
        var picks = new List<SeasonalPerk>();
        foreach (var id in array.EnumerateArray().Select(x => x.GetString()).Distinct())
        {
            var perk = known.FirstOrDefault(x => x.Id.ToString() == id);
            if (perk is null)
            {
                Logger.Warning($"[SeasonalModifiers] Ignoring unknown modifier '{id}'");
            }
            else if (picks.Any(x => Excludes(x, perk) || Excludes(perk, x)))
            {
                Logger.Warning($"[SeasonalModifiers] Ignoring modifier '{id}': it conflicts with another pick");
            }
            else
            {
                picks.Add(perk);
            }
        }

        return picks;
    }

    private static bool Excludes(SeasonalPerk a, SeasonalPerk b) =>
        a.MutuallyExclusiveSeasonalPerkIds?.Contains(b.Id) == true;

    /// The client expects the server to have rolled which items trigger each item-use perk.
    private static void RollItemPerks(PmcData pmc, List<SeasonalPerk> active)
    {
        var rolls = new Dictionary<MongoId, AllergyPerkEffectParameters>();
        foreach (var perk in active)
        {
            var effect = perk.Effects?.FirstOrDefault(x => x.EffectId == "allergy");
            if (effect is null)
            {
                continue;
            }

            var candidates = Items.Values.Where(x => Matches(effect.ItemFilter, x)).Select(x => x.Id).ToArray();
            Random.Shared.Shuffle(candidates);
            rolls[perk.Id] = new AllergyPerkEffectParameters
            {
                TargetItems = candidates.Take(effect.RandomSlotCount ?? candidates.Length).ToList(),
            };
        }

        pmc.SeasonalPerkEffectParameters = new SeasonalPerkEffectParameters { Allergy = rolls };
    }

    private static bool Matches(SeasonalPerkItemFilter? filter, TemplateItem item) =>
        item.Type == "Item"
        && item.Properties?.QuestItem != true
        && filter?.Include?.Any(x => MatchesEntry(x, item)) == true
        && filter.Exclude?.Any(x => MatchesEntry(x, item)) != true;

    private static bool MatchesEntry(SeasonalPerkFilterEntry entry, TemplateItem item) =>
        entry.Field switch
        {
            "_tpl" => item.Id.ToString() == entry.Value,
            "ParentId" => HasAncestor(item, entry.Value),
            _ => false,
        };

    /// Filters name broad categories such as "food and drink", whose items sit in subcategories.
    public static bool HasAncestor(TemplateItem item, string? categoryId)
    {
        var current = item;
        while (Items.TryGetValue(current.Parent, out var parent))
        {
            if (parent.Id.ToString() == categoryId)
            {
                return true;
            }

            current = parent;
        }

        return false;
    }

    /// Only ever raises a skill, since some editions start with higher ones.
    private static void RaiseSkills(PmcData pmc, SeasonalPerkEffect effect)
    {
        if (pmc.Skills is null)
        {
            return;
        }

        var target = (effect.IntValue ?? 0) * ProgressPerLevel;
        var skills = pmc.Skills.Common?.ToList() ?? [];
        foreach (var name in effect.SkillIds ?? [])
        {
            if (!Enum.TryParse<SkillTypes>(name, out var id))
            {
                continue;
            }

            var skill = skills.FirstOrDefault(x => x.Id == id);
            if (skill is null)
            {
                skill = new CommonSkill { Id = id };
                skills.Add(skill);
            }

            skill.Progress = Math.Max(skill.Progress, target);
        }

        pmc.Skills.Common = skills;
    }
}

public class CreateProfilePatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(ProfileController).GetMethod(nameof(ProfileController.CreateProfile))!;

    [PatchPostfix]
    public static void Postfix(ProfileCreateRequestData request, MongoId sessionId, ref ValueTask<string> __result)
    {
        __result = Modifiers.SaveAfter(__result, request, sessionId);
    }
}
