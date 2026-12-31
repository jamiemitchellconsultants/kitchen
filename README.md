# Kitchen

Scan a kitchen, then generate and compare design options for it.

| Step | What it adds | Status |
| --- | --- | --- |
| 1. Foundations | Room format, API and database in Docker | Built |
| 2. Scanner | iPhone app that scans the room and sends it to the API | Planned |
| 3. Planner | Browser app to lay out units and see each option in 3D | Planned |
| 4. Product finder | Real products, with sizes and prices, in place of generic units | Planned |

## Run it

You need Docker Desktop. The sample loader also needs `jq`.

```bash
echo "POSTGRES_PASSWORD=$(openssl rand -hex 16)" > .env   # first time only
docker compose up --build --detach
./scripts/load-sample.sh                                  # a made-up room with two design options
```

- Rooms: <http://localhost:8080/api/rooms>
- API description: <http://localhost:8080/openapi/v1.json>

The API has no sign-in, so it only accepts connections from your own machine. Your data stays in a
Docker volume. `docker compose down` keeps it; `docker compose down --volumes` deletes it.

## Rooms and options

A **room** is the measured space. A **design option** is one possible layout for it. A room can have
any number of options, and copying an option gives you a variation to change without losing the
original. [docs/room-format.md](docs/room-format.md) defines both.

| Request | Does |
| --- | --- |
| `GET`, `POST /api/rooms` | List or add rooms |
| `GET`, `PUT`, `DELETE /api/rooms/{id}` | Read, correct or delete a room and its options |
| `GET`, `POST /api/rooms/{id}/options` | List or add options for a room |
| `GET`, `PUT`, `DELETE /api/options/{id}` | Read, change or delete an option |
| `POST /api/options/{id}/copy` | Copy an option under a new name |

## Test it

You need the .NET 10 SDK and a PostgreSQL to test against. The tests add rooms, so use a throwaway one:

```bash
docker run --rm --detach --name kitchen-test-db --publish 127.0.0.1:5433:5432 \
  --env POSTGRES_USER=kitchen --env POSTGRES_HOST_AUTH_METHOD=trust postgres:18-alpine
ConnectionStrings__Kitchen="Host=localhost;Port=5433;Username=kitchen;Database=kitchen" \
  dotnet test --solution Kitchen.slnx
docker stop kitchen-test-db
```

## This repository is public

Never commit a real room, a photo, a scan or a credential. Git ignores `private/`, `scans/`, `.env`
and scan and photo file types, and CI fails if one is committed anyway. Rooms in `samples/` are invented.
