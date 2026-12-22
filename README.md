# Dad's Decals

A Derail Valley mod for putting decals on locomotives, tenders and wagons: road numbers, logos, warning stripes, placards, anything you have as a PNG or can type. Decals wrap around curved and angled surfaces, sit in the game's lighting, shadows and fog, and every car keeps its own layout in your save.

![An S060 tank engine covered in decals: anime stickers, cats, stripes, placards and rosy glowing cheeks on the smokebox](docs/images/showcase-s060-side.webp)

**Version 1.0.0.** Please report problems on the [issue tracker](https://github.com/james-taplin/dads-decals/issues).

## Features
- **Works on any car**: vanilla and custom (CCL) locos, tenders and wagons. Loco authors don't need to do anything.
- **Inside the cab too**: decals on interior walls, ceilings, backheads and dashes.
- **Place with the mouse**: a live preview follows the cursor (the exterior camera works too).
- **Edit placed decals**: select, drag, change any setting live, duplicate, delete, undo/redo.
- **Keep level, snapping and mirror to the other side**: linked twins follow your edits.
- **Text decals**: any font installed in Windows, with outline, bold/italic and alignment.
- **Auto road numbers**: `{n}` becomes 42 on L-042. One layout can number a whole fleet.
- **Paint look**: colour picker with an eyedropper, finish presets, glow, procedural grime and chipping.
- **Layouts**: saved per car in your save, templates per livery, copy between cars, export/import for sharing, and a layout per paint scheme (including Skin Manager skins).
- **Multiplayer**: with [Derail Valley Multiplayer](https://github.com/AMacro/dv-multiplayer), everyone can place and edit decals together, custom pictures included. Players without Dad's Decals can still join.
- **Example decals included**: warning stripes, OSHA-style placards, voltage labels, fuel labels, access markings and DVRT-style logos.

![The Dad's Decals window in the Edit tab, with the selected decal's settings in the Decal toolbox](docs/images/gui-edit.png)

Keep it tidy:

| | | |
|---|---|---|
| ![A tender with a DVRT herald, road number, fluid labels and a DVRT logo](docs/images/showcase-tender-herald.webp) | ![Two-line DVRT lettering, chipped road number and fluid labels on a tender](docs/images/showcase-tender-lettering.webp) | ![Road number, stencil text, hazard stripe and a rotated chipped slogan on a tender](docs/images/showcase-tender-rekt.png) |

Or go completely overboard:

| | |
|---|---|
| ![The S060 from the front, with a glowing smiley face on the smokebox door](docs/images/showcase-s060-front.webp) | ![The back of the S060's cab covered in cat stickers and a caution placard](docs/images/showcase-s060-rear.webp) |

## Requirements
- [Unity Mod Manager](https://www.nexusmods.com/site/mods/21)
- [Mod Toolbar](https://github.com/imagitama/derail-valley-mod-toolbar) (the Decals window lives in it)
- Optional: [Derail Valley Multiplayer](https://github.com/AMacro/dv-multiplayer) 0.1.16.0-Beta or newer, for [multiplayer](wiki/Multiplayer.md)

## Quick start
1. Download `DadsDecals-<version>.zip` from [Releases](https://github.com/james-taplin/dads-decals/releases) and install it with Unity Mod Manager.
2. In game, free the cursor and click **DD** (Dad's Decals) on the Mod Toolbar.
3. Click an image in the **Place** tab, point at a car and left-click.

The full guide is in the **[wiki](wiki/Home.md)**:
- [Installation](wiki/Installation.md)
- [Placing decals](wiki/Placing-Decals.md)
- [Editing decals](wiki/Editing-Decals.md)
- [Text and road numbers](wiki/Text-and-Road-Numbers.md)
- [Colour, finish and weathering](wiki/Colour-Finish-and-Weathering.md)
- [Layouts and sharing](wiki/Layouts-and-Sharing.md)
- [Your own images](wiki/Your-Own-Images.md)
- [Multiplayer](wiki/Multiplayer.md)
- [FAQ and troubleshooting](wiki/FAQ-and-Troubleshooting.md)
- [How it works](wiki/How-It-Works.md)

What's new: see the [changelog](CHANGELOG.md).

## Building from source
Needs the .NET SDK (8+) and a Derail Valley install. See [How it works](wiki/How-It-Works.md#building-from-source) for the shader and packaging scripts.

```
cd src/DadsDecals.Multiplayer
dotnet build -c Release -p:Deploy=true
```

## Credits and licence
Code and example images are MIT licensed (see [LICENSE](LICENSE)). The projection technique was inspired by KSP's Conformal Decals; no code was taken from it.

This is a fan-made mod, not affiliated with or endorsed by Altfuture. "Derail Valley" and "DVRT" are names from the game. The DVRT-style example logos are original drawings, not the game's artwork.
