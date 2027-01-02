# Room and option format

The scanner, planner and product finder all use this format. `samples/` has a full example, and
`src/Kitchen.Api/Model.cs` is the definition in code.

## Coordinates

- Every length is a whole number of **millimetres**.
- Looking down from above, **X** runs right and **Y** runs up the page. Heights are measured up from the floor.
- Angles are in degrees, **anticlockwise** as seen from above.

```
corner 3 ──── wall 2 ──── corner 2
   │                         │
 wall 3                    wall 1        Y
   │                         │           ↑
corner 0 ──── wall 0 ──── corner 1       └─→ X
```

## Room

| Field | Meaning |
| --- | --- |
| `name` | What to call it |
| `source` | `sample`, `measured` or `scanned` |
| `ceilingHeight` | Floor to ceiling. Sloping ceilings are not supported yet. |
| `corners` | Inside corners of the room, **anticlockwise**. Wall *n* runs from corner *n* to the next one, and the last wall returns to corner 0. |
| `openings` | Doors, windows and open archways |
| `services` | Where water, waste, gas, electricity, extraction, a boiler or a radiator is |

A room can have up to 500 `corners`, 200 `openings` and 200 `services`.

An opening's `offset` is the distance along its wall from the wall's first corner to the near edge of
the opening. Its `sill` is the height of its bottom edge, so a door has a sill of 0. Doors open into the room.
A door can have a `hinge`, `left` or `right`, which is its side seen from inside the room. Without it, the planner keeps
clear the whole square that the door could swing through.

## Design option

An option has a `name`, `notes` of up to 20,000 characters, a list of up to 1,000 `placements` and, if you like, `finishes` and
`locked`. Each placement is a cabinet, worktop or appliance:

| Field | Meaning |
| --- | --- |
| `kind` | `base`, `wall`, `tall`, `worktop` or `appliance` |
| `label` | What it is |
| `width`, `depth`, `height` | Its size, before rotation |
| `x`, `y` | The **centre** of its footprint |
| `elevation` | Height of its underside, 0 for anything on the floor |
| `rotation` | From 0 up to, but not including, 360. At 0 its back faces down the page, against wall 0 of the example. |
| `model` | Optional. What to draw it as: `doors`, `drawers`, `worktop`, `sink`, `sinkUndermount`, `hob`, `hobInduction`, `hobTwoBurner`, `hobWok`, `hobMixed`, `oven`, `cooker`, `hood`, `hoodBox`, `duct`, `fridgeFreezer`, `fridgeFreezerSteel`, `dishwasher`, `washer`, `boiler`, `boilerOnView`, `table`, `chair`, `cutOut` or `panel` |
| `hinge` | Optional, for things with doors. The side they are hinged as you face them: `left`, `right`, or `both` for a pair that opens from the middle. Without it, doors up to 650 wide are hinged on the left and wider ones are a pair. |
| `rounding` | Optional, for `cutOut`. The radius where the worktop's straight edges turn into the hole. Without it, they meet at a point. |
| `frontCorners` | Optional, for a `worktop`. The radius of its front corners as you face it: `left`, `right` or both. A corner without one is square. |
| `product` | Optional. The real product chosen: its `name`, and if known its `price` in pounds and `url`. It is a copy, so changing your list of products doesn't change a design. |

In a rectangular room drawn as above, units backing onto walls 0, 1, 2 and 3 have rotations 0, 90, 180 and 270.

The planner draws a 40 mm worktop on every base unit and under-counter appliance, so a `height` of 870 gives
a finished worktop at 910. Use a `worktop` placement only to bridge a gap. A sink or hob is a placement of its
own, set into whatever is beneath it. `sink` is steel with its own drainer. `sinkUndermount` is a bowl under the worktop, with the
drainer carved into the worktop if it is at least 650 wide. `hob` is a steel gas hob with four or more burners. The others are black glass: `hobTwoBurner`
and `hobWok` are narrow gas modules to put side by side, and `hobMixed` has one gas burner on the left as you face it, then induction.
`fridgeFreezer` is built in behind doors that match the units, and `fridgeFreezerSteel` is freestanding with no handles.
`hood` has a sloping canopy and `hoodBox` a flat one. `duct` is a round pipe that runs along its width.
`boiler` is in a cupboard, and `boilerOnView` is the boiler itself, with its flue and pipes.
`cutOut` is a round hole through the worktops it is over, as wide as the placement. Where it hangs over an edge, it takes a bite out of it.
`panel` is a plain board that closes a gap, in the same finish as the doors. It has no plinth, and no worktop of its own.

`finishes` has these fields. The first five rows are required if it is there, and the rest are optional:

| Field | Meaning |
| --- | --- |
| `doors`, `walls` | Colours, such as `#f2f2ee` |
| `worktop` | `oak`, `walnut`, `white`, `grey`, `black` or `paleStone` |
| `floor` | `stoneTile`, `darkTile`, `oak`, `walnut` or `metallicResin` (dark grey, with pale metallic mist) |
| `splashback` | `none`, `metroTile` or `worktop` |
| `wallDoors` | The colour of wall units and the cupboard round a boiler, if it isn't the same as `doors` |
| `sheen` | `satin` (if left out) or `gloss`, for all doors and drawers |
| `handles` | `bar` (if left out) or `none`, which opens units on the floor by a rail set in above each front |

An option with `locked` set to `true` can be copied or unlocked, but not changed or deleted. To unlock it, save it
with `locked` left out or `false` and nothing else changed. Copies start unlocked. Deleting a room deletes its
options, locked or not.

## Product

Your list of real products is kept apart from rooms and options, at `/api/groups/{group}/products`. Each has a `name`, a
`kind` and `model` as above, and its own `width`, `depth` and `height`. `price` (in pounds), `url` and `image`
are optional.

Using a product in a design doesn't always give the placement the same size. A built-in oven takes up the
whole of its 600 mm gap, and a base unit's feet are adjusted to keep the worktop level.

## Kitchen files

The planner exports a room with all its options as one `.kitchen.json` file, `{ "room": …, "options": [ … ] }`,
and can import it again. Git ignores these files, because they describe a real home.

## What the API checks

It refuses rooms whose walls cross, openings that overlap or don't fit their wall, and any missing,
misspelt or out-of-range field. It accepts options that don't fit, so that you can save work in progress. The
planner warns about those: units that overlap, leave the room, stand just clear of their wall, hit the ceiling, or block a
door or window. It also warns about a service outside the room, as after a wall was corrected.
