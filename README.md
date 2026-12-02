There are bugs
N6 Not in the middle
Not copying building skins
# SimpleSymmetryClone

An admin-only symmetry building plugin for Rust (Oxide/uMod). Place a piece once and it is duplicated around a centre point. The copies stay linked, so deleting or upgrading one affects the others.

The centre is **detected automatically** from your foundations, so you never have to stand on the exact middle of a hexagon.

> Inspired by the symmetry tools on Fortify-style build servers and the commercial *Simple Symmetry* plugin. This is an independent implementation and is not affiliated with either.

## Features

- Rotational symmetry: 2, 3, 4 and 6 sided
- Mirror symmetry: 2 and 4 sided
- Automatic centre and shape detection from placed foundations (triangle and square)
- Always-on in-game marker showing the centre and symmetry axes
- Linked pieces: kill, destroy or demolish one and the rest go with it
- Linked upgrades: upgrade one piece and the copies follow
- Copies deployables, doors, skins, health, container contents and turret authorization
- In-game control panel and chat/console commands

## Installation

1. Copy `SimpleSymmetryClone.cs` into `oxide/plugins/`.
2. The plugin loads automatically and generates `oxide/config/SimpleSymmetryClone.json`.

## Quick start (hexagon of triangle foundations)

1. Type `/sym` to open the panel, or use the commands below.
2. Pick the mode with `/sym n6s` (6-sided is the default).
3. Turn symmetry on with `/sym toggle`.
4. Place your 6 triangle foundations.
5. When the 6th lands, the plugin works out the exact middle by itself and the marker appears.
6. Everything you build after that is copied around the centre.

You can also build the shape first and then run `/sym set` (or press **Set Symmetry**). In that case it tries your selected mode first, then the other modes, and uses whichever fits.

## Commands

| Command | Description |
|---|---|
| `/sym` or `/sym ui` | Toggle the control panel |
| `/sym toggle` / `on` / `off` | Enable or disable symmetry. Enabling with no centre starts auto-detection |
| `/sym set` | Detect the centre from the foundations you are looking at (or nearest to you) |
| `/sym here` | Manual fallback: use your current position as the centre |
| `/sym show` | Display the centre marker |
| `/sym delete` | Remove the centre |
| `/sym auto` | Re-detect the mode from the current layout |
| `/sym n2s` `n3s` `n4s` `n6s` | Normal (rotational) 2, 3, 4 or 6 sided |
| `/sym m2s` `m4s` | Mirrored 2 or 4 sided |

Console equivalents: `symmetry.ui`, `symmetry.toggle`, `symmetry.set`, `symmetry.delete`, `symmetry.auto`, `symmetry.mode <type>`.

## The centre marker

While a centre exists, a marker is drawn at it:

- Green sphere = symmetry on, red sphere = symmetry off
- Yellow line = the first axis, cyan lines = the other rotation axes (magenta in mirror modes)
- A label above shows the current mode

The marker is drawn with Rust's debug drawing (`ddraw`), which is only visible to admins.

## How the automatic detection works

Triangle foundations are not anchored at their own middle, and the game rotates neighbouring pieces differently, so a plain average of their positions is off-centre. The plugin handles this by:

1. Finding the foundations connected to the one you placed or are looking at.
2. Learning, from a **complete** ring, where the true middle of a triangle sits relative to its anchor point. This is remembered for that foundation type until the plugin reloads.
3. Testing candidate centres until the shape is symmetric for the selected mode, and picking the best one.

If detection fails it tells you why, for example `6 connected foundations found, closest fit to N6S is off by 0.84m`. In that case finish the shape, check the mode, or use `/sym here`.

While you are still building, automatic detection never changes your mode. A half-built hexagon would otherwise look like a different shape.

## Configuration

`oxide/config/SimpleSymmetryClone.json`

| Option | Default | Description |
|---|---|---|
| `MaximumCopiesPerPlacement` | `5` | Maximum copies made per placed piece (1 to 12) |
| `CloneDelay` | `0.15` | Seconds to wait before cloning a placed piece |
| `CopyDeployableInventories` | `true` | Copy container contents |
| `CopyTurretAuthorization` | `true` | Copy turret authorized players |
| `CopyHealth` | `true` | Copy health to the copies |
| `CopySkins` | `true` | Copy skins to the copies |
| `RequireAuthLevel2` | `true` | Only auth level 2 (owner) can use the plugin |
| `IncludeDeployables` | `true` | Also copy supported deployables, doors and turrets |
| `LinkedDestroy` | `true` | Destroying one piece destroys its linked copies |
| `LinkedUpgrade` | `true` | Upgrading one piece upgrades its linked copies |

## Permissions

- `simplesymmetryclone.use` allows non-admin players to use the plugin. This only has an effect when `RequireAuthLevel2` is set to `false`.

## Known limitations

- Links between copies are kept in memory only. After a plugin reload or server restart, previously placed pieces are no longer linked.
- The learned triangle offset is also reset on reload, so the first complete shape after a reload is needed to learn it again.
- Mirror modes are the least tested and may not align perfectly with every piece type.
- Debug drawing for the marker requires admin rights.

## Contributing

Issues and pull requests are welcome. When reporting a detection problem, please include the plugin's chat or console message, the mode you selected, and a screenshot of the layout.
