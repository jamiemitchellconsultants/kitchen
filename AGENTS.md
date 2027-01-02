# Instructions for coding agents

Kitchen scans a kitchen, then generates and compares design options for it. See `README.md` for how to
run and test it, and `docs/room-format.md` for the data format and its coordinate system.

- **This repository is public.** Never commit personal information, real rooms, scans, photos, keys or
  secrets. Rooms used in samples and tests are invented. Renders of the real kitchen are allowed in
  `docs/renders/`, as long as they show no measurements. Run `./scripts/check-private-files.sh` before committing.
- The point is to generate options. Keep it easy to have several designs for a room and to compare them.
- It serves several households, each in a private group. Every path under `/api/groups` says who may use it with
  `.Needs(...)`. Such a path is closed to agents with less than `kitchen:all` unless it also has `.Agents(...)`, and a path
  for managing people needs `.PeopleOnly()`. Of these paths, the iPhone scanner reaches only those with `.Scanner()`, which
  are for reading, adding and updating rooms.
- The live site is deployed from a private repository: never name its address here.
- Lengths are whole millimetres everywhere. Convert at the edges, such as RoomPlan's metres.
- Changes reach `main` through a pull request with passing CI.
- Keep GitHub Actions short. The iPhone app is not built there, so when `ios/` changes, run
  `./scripts/check-ios.sh` on a Mac before merging and say in the pull request that it passed.
- If the room format changes, update `Model.cs`, `docs/room-format.md`, `samples/` and
  `ios/RoomConversion/Sources/RoomConversion/Room.swift` together.
- The planner also reads the format, so change `web/src/model.ts` with it. Design options are not used in `ios/`.
- In `web/`, keep geometry, snapping and fit checks free of React and three.js, and test them in `planner.test.ts`.
- In `ios/`, code that doesn't need RoomPlan belongs in the `RoomConversion` package, where it can be tested without a phone.
