# Seasonal Modifiers for PvE

Brings the seasonal character modifiers to normal PvE characters. When you create a PvE character, the game's own modifier picker appears, and your picks apply to that character.

## What it does

- **Picker at character creation.** Choose positive and negative modifiers with the usual point system.
- **Common modifiers are optional.** The six modifiers that are normally forced on everyone can each be switched on or off. Click a row to toggle it. All start on.
- **Works with prestige.** Prestiging creates a new character, so you choose again.

The game applies most modifiers itself (stamina, bleeding, fractures, energy, hydration, allergies and so on). This mod adds the ones that need the server:

| Modifier | Effect |
|---|---|
| Personality Vacuum, Third Leg | Trader money prices change, also for those traders' flea offers. Barters stay the same |
| Handyman | Crafts and scav cases finish sooner |
| Incompetent, Average, Prodigy, The Tarkov Shooter | Skill speed and caps also count outside raids |
| No FiR for Hideout | Hideout upgrades accept items that were not found in raid |
| Kappa Protocol | The container arrives by mail |
| Street Tax | Fence mails 150,000 roubles, 1,000 dollars and 1,000 euros every week |

## Effects with numbers I chose

SPT has no data for these, so they are not copies of the live season:

- **Black Division:** 30% chance per raid of a squad of 3-4 on Woods, Shoreline, Streets and high-level Ground Zero. They use the regular Black Division gear.
- **Armor Shortage:** about 65% of the traders' armor offers are missing. The selection changes at each restock.
- **Lucky:** 20% chance of a valuable item by mail after you survive a PMC raid.
- **Unlucky:** 20% chance per raid that every boss who can appear on the map does.

## Install

1. Close the game and the SPT server.
2. Extract the zip into your SPT folder, the one that contains `BepInEx` and `SPT_Runtime`.
3. Start the server, then the game.

You should then have:

- `BepInEx/plugins/SeasonalModifiersPvE/SeasonalModifiersPvE.Client.dll`
- `SPT_Runtime/user/mods/SeasonalModifiersPvE/SeasonalModifiersPvE.Server.dll`

## Use

Create a new PvE character. Choose your modifiers when the picker appears, and turn common modifiers on or off on their page. Existing characters cannot add modifiers: you need a new character or a prestige.

## Options

Both are off by default. Change them in `BepInEx/config/com.haywirehayley.seasonalmodifierspve.cfg`, which appears after the first start, or in game with the BepInEx Configuration Manager if you have it.

| Setting | What it does |
|---|---|
| `NoPointCosts` | `true` makes every positive modifier free |
| `ExtraPoints` | Extra points to start with, from 0 to 200 |

Modifiers that exclude each other still do.

## Uninstall

Close the game and server, then delete the two `SeasonalModifiersPvE` folders above. A character keeps the modifiers it was created with, and the game still applies the ones it handles itself.

## Good to know

- For SPT 5.0 only.
- This is an early release. The server effects were tested on a separate SPT server. Effects during a raid, including how Black Division behaves, have had little testing, so please report problems.
- Fika is untested.
- The picker is enabled by changing one value in the game's memory at startup. No game files are changed. If the check is not found, the picker stays off and the BepInEx log says so.
- The mod does not use the network.

## Building

You need the .NET 10 SDK and an SPT 5.0 install whose game has been started once, so BepInEx has generated `BepInEx/interop`.

```
dotnet build Server -c Release -p:SptPath=C:\path\to\SPT
dotnet build Client -c Release -p:SptPath=C:\path\to\SPT
```

## License

MIT
