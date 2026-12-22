# Multiplayer

Dad's Decals works with [Derail Valley Multiplayer](https://github.com/AMacro/dv-multiplayer) (0.1.16.0-Beta or newer). Everyone who has Dad's Decals sees the same decals, and everyone can place and edit them. Single player works exactly the same with or without Multiplayer installed.

## Who needs what
| Player | What happens |
|---|---|
| Has Dad's Decals 1.0 or newer | Sees everyone's decals, can place and edit |
| Doesn't have Dad's Decals | Can still join and play; just doesn't see decals |
| Has a 0.5 test version | Can join; their decals stay on their own screen until they update |
| Has a version before 0.5 | Can join; gets a chat message saying their version isn't supported in multiplayer |

If the **host** doesn't have Dad's Decals, you can still place decals, but they stay on your own screen and aren't kept after you leave.

## Placing and editing together
- Changes go out when you let go of the mouse, and normally show up for the others within a second or so.
- Several people can work on the same car at once. If two people change the *same decal* at the same moment, the last change to arrive wins.
- **Undo** only undoes your own work.
- Decals are saved in the **host's** save.

## Pictures
A PNG the others don't have is sent to them automatically, a bit at a time so it doesn't hold up the game. Small pictures take a second or two; a 2 MB one takes about 20 seconds.
- **Limits:** 2 MB per PNG, and 4096 pixels on the longest side. The panel tells you if one of yours is too big to share.
- Two players can have different pictures with the same file name; each decal keeps the right one.
- Pictures you receive are kept in `Mods/DadsDecals/Decals/_Multiplayer` and don't show in your palette. If you're the host, keep that folder: your save uses it for decals that guests placed.
- Text decals use your own Windows fonts. If someone doesn't have the font, they'll see the text in a different one.

## Host settings
Open UMM (Ctrl+F10), find **Dad's Decals** and open its settings:
- **Guests can place and edit decals**: untick it to make decals view only for guests.
- **Block**: pick a guest who's in the game, or type a name. A blocked player can't place or edit, and everything they placed in multiplayer is removed.
- **Unblock**: lets them place again. Removed decals don't come back.

Blocking goes by the player's name, so it won't stop someone who changes theirs. For that, use Multiplayer's own kick or a password.

## Something looks wrong
Click **Create debug zip** in the **Debug** tab, ideally on both the host's and the guest's PC, and attach the zips to a [bug report](https://github.com/james-taplin/dads-decals/issues). More detail: [multiplayer testing guide](../docs/MULTIPLAYER-TESTING.md).
