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

An opening's `offset` is the distance along its wall from the wall's first corner to the near edge of
the opening. Its `sill` is the height of its bottom edge, so a door has a sill of 0.

## Design option

An option has a `name`, `notes` and a list of `placements`. Each placement is a cabinet, worktop or appliance:

| Field | Meaning |
| --- | --- |
| `kind` | `base`, `wall`, `tall`, `worktop` or `appliance` |
| `label` | What it is |
| `width`, `depth`, `height` | Its size, before rotation |
| `x`, `y` | The **centre** of its footprint |
| `elevation` | Height of its underside, 0 for anything on the floor |
| `rotation` | From 0 up to, but not including, 360. At 0 its back faces down the page, against wall 0 of the example. |

In a rectangular room drawn as above, units backing onto walls 0, 1, 2 and 3 have rotations 0, 90, 180 and 270.

## What the API checks

It refuses rooms whose walls cross, openings that overlap or don't fit their wall, and any missing,
misspelt or out-of-range field. It does **not** yet check whether placements overlap each other, block a
door or fall outside the room. That comes with the planner in step 3.
