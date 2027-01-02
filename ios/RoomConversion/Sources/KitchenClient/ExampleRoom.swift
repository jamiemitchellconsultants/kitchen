import RoomConversion

/// The made-up room in samples/room.json, for trying the app without scanning.
public let exampleRoom = Room(
    name: "Sample kitchen (made up)", source: .sample, ceilingHeight: 2400,
    corners: [Corner(x: 0, y: 0), Corner(x: 4200, y: 0), Corner(x: 4200, y: 3000), Corner(x: 0, y: 3000)],
    openings: [
        Opening(kind: .window, wall: 0, offset: 1500, width: 1200, height: 1050, sill: 1050),
        Opening(kind: .door, wall: 2, offset: 2500, width: 838, height: 1981, sill: 0, hinge: .left),
    ],
    services: [
        ServicePoint(kind: .water, x: 2100, y: 0, height: 400),
        ServicePoint(kind: .waste, x: 2300, y: 0, height: 300),
        ServicePoint(kind: .electric, x: 4200, y: 1500, height: 300),
    ])
