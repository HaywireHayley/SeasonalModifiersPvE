using System.Reflection;
using System.Text.Json;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Callbacks;
using SPTarkov.Server.Core.Controllers;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Helpers.Traders;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Eft.Match;
using SPTarkov.Server.Core.Models.Eft.Ragfair;
using SPTarkov.Server.Core.Models.Eft.Seasons;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Servers;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.InRaid;
using SPTarkov.Server.Core.Utils;

namespace SeasonalModifiersPvE;

/// The game applies most modifiers itself. This file covers the ones it leaves to the server.
internal static class Effects
{
    public static readonly MongoId ArmorShortage = new("69ce5d9296f3b267fa08f137");
    public static readonly MongoId BlackDivision = new("69ce5e104e0a1c7ca20781c9");
    public static readonly MongoId StreetTax = new("69c40cb782362c4aff041510");
    public static readonly MongoId Lucky = new("6a5789f713792e2c7c0d2a5b");
    public static readonly MongoId Unlucky = new("6a578ac032cea863f505beed");

    public static HideoutTable Hideout = null!;
    public static HttpResponseUtil Http = null!;
    public static HandbookHelper Handbook = null!;

    public static void EnablePatches()
    {
        new CraftTimePatch().Enable();
        new SkillGainPatch().Enable();
        new TraderAssortPatch().Enable();
        new FleaSearchPatch().Enable();
        new FleaOfferPatch().Enable();
        new HideoutAreasPatch().Enable();
        new RaidStartPatch().Enable();
        new RaidEndPatch().Enable();
        new GameStartPatch().Enable();
    }

    public static PmcData? Pmc(MongoId sessionId) =>
        Modifiers.SaveServer.GetProfiles().TryGetValue(sessionId, out var profile)
            ? profile.CharacterData?.PmcData
            : null;

    public static bool Has(PmcData? pmc, MongoId perkId) => pmc?.SeasonalPerks?.Contains(perkId) == true;

    public static IEnumerable<SeasonalPerkEffect> Of(PmcData? pmc, string effectId)
    {
        if (pmc?.SeasonalPerks is not { Count: > 0 } ids)
        {
            return [];
        }

        return (Modifiers.Perks.Common ?? [])
            .Concat(Modifiers.Perks.Personal ?? [])
            .Where(x => ids.Contains(x.Id))
            .SelectMany(x => x.Effects ?? [])
            .Where(x => x.EffectId == effectId);
    }

    public static double Product(IEnumerable<SeasonalPerkEffect> effects) =>
        effects.Aggregate(1.0, (total, x) => total * (x.Multiplicator ?? 1));

    public static double BuyPriceMultiplier(PmcData? pmc, MongoId traderId) =>
        Product(
            Of(pmc, "trader_prices_by_trader_multiplicator")
                .Where(x => x.TradeAction == "buy" && x.TraderIds?.Contains(traderId) == true)
        );

    public static bool IsMoney(MongoId template) =>
        template == Money.ROUBLES || template == Money.DOLLARS || template == Money.EUROS || template == Money.GP;

    public static double Scale(double price, double multiplier) => Math.Max(1, Math.Round(price * multiplier));

    public static bool Chance(double percent) => Random.Shared.NextDouble() * 100 < percent;
}

/// The game subtracts the modifier's 13% from the base time alongside the Crafting skill's own reduction.
/// Doing the same here keeps the server from calling a craft unfinished when the game shows it done.
public class CraftTimePatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(HideoutHelper).GetMethod(nameof(HideoutHelper.GetSkillProductionTimeReduction))!;

    [PatchPostfix]
    public static void Postfix(PmcData pmcData, double productionTime, SkillTypes skill, ref double __result)
    {
        if (skill == SkillTypes.Crafting)
        {
            __result += productionTime * (1 - Effects.Product(Effects.Of(pmcData, "craft_time_multiplicator")));
        }
    }
}

/// Skill gains outside raids (crafting, repairs, treatment, quests) are worked out by the server.
public class SkillGainPatch : AbstractPatch
{
    private const double ProgressPerLevel = 100;

    protected override MethodBase GetTargetMethod() =>
        typeof(ProfileHelper)
            .GetMethods()
            .Single(x => x.Name == nameof(ProfileHelper.AddSkillPointsToPlayer) && x.GetParameters().Length == 5);

    [PatchPrefix]
    public static bool Prefix(
        PmcData pmcProfile,
        SkillTypes skill,
        ref double pointsToAddToSkill,
        bool useSkillProgressRateMultiplier,
        out double __state
    )
    {
        __state = Find(pmcProfile, skill)?.Progress ?? 0;
        if (For(pmcProfile, skill, "skill_not_growing").Any() || __state >= Cap(pmcProfile, skill))
        {
            return false;
        }

        // Fixed quest rewards do not use the progress rate, so they are not sped up or slowed down either.
        if (useSkillProgressRateMultiplier)
        {
            pointsToAddToSkill *= Effects.Product(For(pmcProfile, skill, "skill_experience_multiplicator"));
        }

        return true;
    }

    [PatchPostfix]
    public static void Postfix(PmcData pmcProfile, SkillTypes skill, double __state)
    {
        var cap = Math.Max(Cap(pmcProfile, skill), __state);
        if (Find(pmcProfile, skill) is { } gained && gained.Progress > cap)
        {
            gained.Progress = cap;
        }
    }

    private static CommonSkill? Find(PmcData pmc, SkillTypes skill) =>
        pmc.Skills?.Common?.FirstOrDefault(x => x.Id == skill);

    private static IEnumerable<SeasonalPerkEffect> For(PmcData pmc, SkillTypes skill, string effectId) =>
        Effects.Of(pmc, effectId).Where(x => x.SkillIds?.Contains(skill.ToString()) == true);

    private static double Cap(PmcData pmc, SkillTypes skill) =>
        For(pmc, skill, "skill_max_level_cap")
            .Select(x => (x.IntValue ?? int.MaxValue) * ProgressPerLevel)
            .DefaultIfEmpty(double.MaxValue)
            .Min();
}

/// The game only shows the price modifier in a tooltip and expects the stock list to be priced already.
public class TraderAssortPatch : AbstractPatch
{
    private const int ArmorHiddenPercent = 65;

    protected override MethodBase GetTargetMethod() =>
        typeof(TraderAssortHelper).GetMethod(nameof(TraderAssortHelper.GetAssort))!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionId, MongoId traderId, ref TraderAssort __result)
    {
        var pmc = Effects.Pmc(sessionId);
        if (__result is null || pmc?.SeasonalPerks is not { Count: > 0 })
        {
            return;
        }

        var multiplier = Effects.BuyPriceMultiplier(pmc, traderId);
        if (multiplier != 1 && __result.BarterScheme is { } schemes)
        {
            __result = __result with
            {
                BarterScheme = schemes.ToDictionary(
                    x => x.Key,
                    x => x.Value.Select(option => option.Select(y => Priced(y, multiplier)).ToList()).ToList()
                ),
            };
        }

        if (Effects.Has(pmc, Effects.ArmorShortage))
        {
            __result = WithoutScarceArmor(__result);
        }
    }

    private static BarterScheme Priced(BarterScheme part, double multiplier) =>
        Effects.IsMoney(part.Template) && part.Count is { } count
            ? part with { Count = Effects.Scale(count, multiplier) }
            : part;

    private static TraderAssort WithoutScarceArmor(TraderAssort assort)
    {
        var items = assort.Items ?? [];
        var children = items.Where(x => x.ParentId is not null).ToLookup(x => x.ParentId!);
        var hidden = new HashSet<string>();
        foreach (var offer in items.Where(x => x.ParentId == "hideout"))
        {
            var tree = new List<Item> { offer };
            for (var i = 0; i < tree.Count; i++)
            {
                tree.AddRange(children[tree[i].Id.ToString()]);
            }

            if (tree.Any(IsArmor) && IsScarce(offer.Id.ToString(), assort.NextResupply ?? 0))
            {
                hidden.UnionWith(tree.Select(x => x.Id.ToString()));
            }
        }

        return assort with
        {
            Items = items.Where(x => !hidden.Contains(x.Id.ToString())).ToList(),
            BarterScheme = assort
                .BarterScheme?.Where(x => !hidden.Contains(x.Key.ToString()))
                .ToDictionary(x => x.Key, x => x.Value),
            LoyalLevelItems = assort
                .LoyalLevelItems?.Where(x => !hidden.Contains(x.Key.ToString()))
                .ToDictionary(x => x.Key, x => x.Value),
        };
    }

    private static bool IsArmor(Item item) =>
        Modifiers.Items.TryGetValue(item.Template, out var template) && template.Properties?.ArmorClass > 0;

    /// Fixed per offer until the trader restocks, so stock does not change while the player is shopping.
    private static bool IsScarce(string offerId, double resupply)
    {
        var hash = 2166136261u;
        foreach (var letter in $"{offerId}{resupply:F0}")
        {
            hash = (hash ^ letter) * 16777619;
        }

        hash ^= hash >> 15;
        return hash % 100 < ArmorHiddenPercent;
    }
}

/// Trader offers listed on the flea market follow the trader's own prices. Offers are shared by everyone,
/// so changed ones are copies.
internal static class FleaPrices
{
    public static RagfairOffer Apply(PmcData? pmc, RagfairOffer offer)
    {
        if (offer?.User is not { MemberType: MemberCategory.Trader } seller)
        {
            return offer!;
        }

        var multiplier = Effects.BuyPriceMultiplier(pmc, seller.Id);
        var requirements = offer.Requirements?.ToList() ?? [];
        if (multiplier == 1 || requirements.Count == 0 || !requirements.All(x => Effects.IsMoney(x.TemplateId)))
        {
            return offer;
        }

        return offer with
        {
            Requirements = requirements
                .Select(x => x with { Count = Effects.Scale(x.Count ?? 0, multiplier) })
                .ToList(),
            RequirementsCost = offer.RequirementsCost * multiplier,
            SummaryCost = offer.SummaryCost * multiplier,
        };
    }
}

public class FleaSearchPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(RagfairController).GetMethod(nameof(RagfairController.GetOffers))!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionID, GetOffersResult __result)
    {
        var pmc = Effects.Pmc(sessionID);
        if (__result?.Offers is { } offers && Effects.Of(pmc, "trader_prices_by_trader_multiplicator").Any())
        {
            __result.Offers = offers.Select(x => FleaPrices.Apply(pmc, x)).ToList();
        }
    }
}

public class FleaOfferPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(RagfairController).GetMethod(nameof(RagfairController.GetOfferByInternalId))!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionId, ref RagfairOffer __result)
    {
        __result = FleaPrices.Apply(Effects.Pmc(sessionId), __result);
    }
}

/// The game reads the Found in Raid condition from the hideout data, so this player gets a copy without it.
public class HideoutAreasPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(DataCallbacks).GetMethod(nameof(DataCallbacks.GetHideoutAreas))!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionID, ref ValueTask<StreamedJsonBody> __result)
    {
        if (Effects.Of(Effects.Pmc(sessionID), "hideout_fir").Any(x => x.Mode == "not_require"))
        {
            var areas = Effects.Hideout.Areas.Select(WithoutFoundInRaid).ToList();
            __result = new ValueTask<StreamedJsonBody>(Effects.Http.GetStreamedBody(areas));
        }
    }

    private static HideoutArea WithoutFoundInRaid(HideoutArea area) =>
        area with
        {
            Stages = area.Stages?.ToDictionary(
                x => x.Key,
                x =>
                    x.Value with
                    {
                        Requirements = x
                            .Value.Requirements?.Select(y =>
                                y.IsSpawnedInSession == true ? y with { IsSpawnedInSession = false } : y
                            )
                            .ToList(),
                        Improvements = x
                            .Value.Improvements?.Select(y =>
                                y with
                                {
                                    Requirements = y
                                        .Requirements?.Select(z => z with { IsSpawnedInSession = false })
                                        .ToList(),
                                }
                            )
                            .ToList(),
                    }
            ),
        };
}

internal static class BlackDivision
{
    private const string Role = "pmcBotBlackDivSeason";
    private const string RegularRole = "pmcbotblackdiv";
    private const double SpawnPercent = 30;

    /// The four maps whose data already says how the seasonal squad treats everyone else.
    private static readonly HashSet<string> Maps = new(StringComparer.OrdinalIgnoreCase)
    {
        "sandbox_high",
        "shoreline",
        "tarkovstreets",
        "woods",
    };

    /// SPT ships the seasonal squad's AI but no gear, so it borrows the regular Black Division's.
    public static void Register(BotTable bots, BotConfig config)
    {
        var role = Role.ToLowerInvariant();
        Borrow(bots.Types, role);
        Borrow(config.Durability.BotDurabilities, role);
        Borrow(config.GuaranteedLoot, role);
        Borrow(config.ItemSpawnLimits, role);
        Borrow(config.Equipment, role);
    }

    private static void Borrow<T>(Dictionary<string, T>? table, string role)
    {
        if (table is not null && !table.ContainsKey(role) && table.TryGetValue(RegularRole, out var regular))
        {
            table[role] = regular;
        }
    }

    public static void AddTo(LocationBase location, string map)
    {
        if (!Maps.Contains(map) || !Effects.Chance(SpawnPercent))
        {
            return;
        }

        location.BossLocationSpawn.Add(
            new BossLocationSpawn
            {
                BossName = Role,
                BossChance = 100,
                BossDifficulty = "normal",
                BossEscortType = Role,
                BossEscortDifficulty = "normal",
                BossEscortAmount = "2,3",
                BossZone = "",
                IsBossPlayer = false,
                IsRandomTimeSpawn = false,
                ShowOnTarkovMap = false,
                ShowOnTarkovMapPvE = false,
                Time = Random.Shared.Next(60, 600),
                TriggerId = "",
                TriggerName = "",
                Delay = 0,
                IgnoreMaxBots = true,
                SpawnMode = ["regular", "pve"],
            }
        );
        Modifiers.Logger.Info($"[SeasonalModifiers] Black Division squad will arrive on {map}");
    }
}

/// Tarkov gives no details for Lucky and Unlucky beyond their flavour text; both effects are this mod's own.
internal static class Fortune
{
    private const double GiftPercent = 20;
    private const double BadRaidPercent = 20;
    private const double GiftMinPrice = 20_000;
    private const double GiftMaxPrice = 200_000;
    private const long GiftStorageSeconds = 7 * 24 * 60 * 60;
    private const string BarterItems = "5448eb774bdc2d0a728b4567";

    public static void SpoilRaid(LocationBase location)
    {
        if (!Effects.Chance(BadRaidPercent))
        {
            return;
        }

        foreach (var boss in location.BossLocationSpawn.Where(IsBossThatMayAppear))
        {
            boss.BossChance = 100;
        }

        Modifiers.Logger.Info("[SeasonalModifiers] Unlucky: every boss of this map will be there");
    }

    private static bool IsBossThatMayAppear(BossLocationSpawn spawn) =>
        spawn.BossChance is > 0 and < 100
        && (spawn.BossName?.StartsWith("boss") == true || spawn.BossName == "sectantPriest");

    public static void RewardSurvivor(MongoId sessionId)
    {
        if (!Effects.Chance(GiftPercent))
        {
            return;
        }

        var gifts = Modifiers
            .Items.Values.Where(x =>
                x.Type == "Item"
                && x.Properties?.QuestItem != true
                && Modifiers.HasAncestor(x, BarterItems)
                && Effects.Handbook.GetTemplatePrice(x.Id) is >= GiftMinPrice and <= GiftMaxPrice
            )
            .ToList();
        if (gifts.Count == 0)
        {
            return;
        }

        var gift = gifts[Random.Shared.Next(gifts.Count)];
        Modifiers.Mail.SendSystemMessageToPlayer(
            sessionId,
            "Audentes fortuna iuvat!",
            [new Item { Id = new MongoId(), Template = gift.Id }],
            GiftStorageSeconds
        );
        Modifiers.Logger.Info("[SeasonalModifiers] Lucky: sent a gift");
    }
}

/// Amounts as listed by the Tarkov wiki for the live season; SPT's data only has the weekly period.
internal static class StreetTax
{
    private const string LastPaidKey = "seasonalStreetTaxPaid";
    private const long MailStorageSeconds = 14 * 24 * 60 * 60;

    public static bool PayIfDue(MongoId sessionId, bool newCharacter = false)
    {
        var pmc = Effects.Pmc(sessionId);
        if (pmc?.Info is null || !Effects.Has(pmc, Effects.StreetTax))
        {
            return false;
        }

        var data = Modifiers.SaveServer.GetProfile(sessionId).SptData;
        var period = Effects.Of(pmc, "scheduled_mail").Select(x => x.PeriodUnixSeconds).Min() ?? 604800;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (data is null || (!newCharacter && now - LastPaid(data.ExtensionData) < period))
        {
            return false;
        }

        data.ExtensionData ??= [];
        data.ExtensionData[LastPaidKey] = now;
        Modifiers.Mail.SendDirectNpcMessageToPlayer(
            sessionId,
            Traders.FENCE.ToString(),
            MessageType.MessageWithItems,
            "Your cut of this week's street tax. Pleasure doing business.",
            [Cash(Money.ROUBLES, 150_000), Cash(Money.DOLLARS, 1_000), Cash(Money.EUROS, 1_000)],
            MailStorageSeconds,
            null,
            null
        );
        Modifiers.Logger.Info("[SeasonalModifiers] Street Tax paid");
        return true;
    }

    private static Item Cash(MongoId currency, double amount) =>
        new()
        {
            Id = new MongoId(),
            Template = currency,
            Upd = new Upd { StackObjectsCount = amount },
        };

    /// A number read back from the profile file arrives as raw JSON.
    private static long LastPaid(Dictionary<string, object>? data) =>
        data?.GetValueOrDefault(LastPaidKey) switch
        {
            long seconds => seconds,
            JsonElement { ValueKind: JsonValueKind.Number } json => json.GetInt64(),
            _ => 0,
        };
}

public class RaidStartPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(LocationLifecycleService).GetMethod(
            "GenerateLocationAndLoot",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
        )!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionId, string name, LocationBase __result)
    {
        var pmc = Effects.Pmc(sessionId);
        if (__result?.BossLocationSpawn is null)
        {
            return;
        }

        if (Effects.Has(pmc, Effects.BlackDivision))
        {
            BlackDivision.AddTo(__result, name);
        }

        if (Effects.Has(pmc, Effects.Unlucky))
        {
            Fortune.SpoilRaid(__result);
        }
    }
}

public class RaidEndPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(LocationLifecycleService).GetMethod(nameof(LocationLifecycleService.EndLocalRaidAsync))!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionId, EndLocalRaidRequestData request, ref Task __result)
    {
        __result = After(__result, sessionId, request);
    }

    private static async Task After(Task ending, MongoId sessionId, EndLocalRaidRequestData request)
    {
        await ending;
        var pmc = Effects.Pmc(sessionId);
        var playedPmc = pmc?.Id is { } id && request.Results?.Profile?.Id == id;
        if (playedPmc && request.Results?.Result == ExitStatus.SURVIVED && Effects.Has(pmc, Effects.Lucky))
        {
            Fortune.RewardSurvivor(sessionId);
        }

        StreetTax.PayIfDue(sessionId);
        // The server saves the profile again at its next regular interval.
    }
}

public class GameStartPatch : AbstractPatch
{
    protected override MethodBase GetTargetMethod() =>
        typeof(GameController).GetMethod(nameof(GameController.GameStart))!;

    [PatchPostfix]
    public static void Postfix(MongoId sessionId, ref Task __result)
    {
        __result = After(__result, sessionId);
    }

    private static async Task After(Task starting, MongoId sessionId)
    {
        await starting;
        StreetTax.PayIfDue(sessionId);
    }
}
