# Kitchen

Scan a kitchen, then generate and compare design options for it.

| Step | What it adds | Status |
| --- | --- | --- |
| 1. Foundations | Room format, API and database in Docker | Built |
| 2. Scanner | iPhone app that scans the room and sends it to the API | Built, and used on a real room |
| 3. Planner | Browser app to lay out units and see each option in 3D | Built |
| 4. Product finder | Real products, with sizes and prices, in place of generic units | Built |

## Run it

You need Docker Desktop. The sample loader also needs `jq`.

```bash
echo "POSTGRES_PASSWORD=$(openssl rand -hex 16)" > .env   # first time only
docker compose up --build --detach
./scripts/load-sample.sh                                  # a made-up room with two design options
```

- Planner: <http://localhost:8080>
- Rooms: <http://localhost:8080/api/rooms>
- API description: <http://localhost:8080/openapi/v1.json>

The API has no sign-in, so it only accepts connections from your own machine. Your data stays in a
Docker volume. `docker compose down` keeps it; `docker compose down --volumes` deletes it.

## Plan a kitchen

Open <http://localhost:8080>. Choose a room, then an option.

- **Add** a unit from the list on the left, then drag it on the plan. Units snap to walls and to each
  other. Hold Alt to place one freely, or use the arrow keys to move it 10 mm (100 mm with Shift).
- **Select** a unit on the plan or in 3D to change its size, position and hinge side. On the plan,
  click again to select what is underneath, such as an oven under a hob. To fit a sink or hob into a
  unit, select the unit first.
- **Copy option** gives you a variation to change. **Compare with** shows two options side by side, with
  the same camera and their storage and worktop figures.
- **Lock** protects an option, such as your kitchen as it is now. You can still look at it, compare it and copy it.
- The list on the right says when something overlaps, doesn't fit, or blocks a door or window.
- **Export** saves a room and all its options as a `.kitchen.json` file, and **Import** loads one. Git
  ignores these files, because they hold real measurements.

Changes save themselves.

### Use real products

Paste a link to a shop's product page under **Your products** and choose **Read**. Check the size and price
it found, then save. **Add** puts the product in the room, and **Replace selected** swaps it for the unit
you have selected. Each option then shows what its products cost, and how many units still have no price.

Some shops refuse to give their pages to anything but a browser. If that happens, open the page yourself,
copy everything on it, and paste it into **Page text**. The planner reads the size and price from that.

A product gives a unit its size, price and link. The pictures still show generic doors, handles and appliances.
Prices are as they were when you chose the product.

### Keep notes with it

**Notes** opens an index of the notes, drawings and photos kept with the kitchen. They are stored in the
database with the rooms, so one backup covers both. The planner shows them but can't change them. Add or replace
one through the API, which takes Markdown, PNG, JPEG, PDF and JSON files of up to 20 MB:

```bash
curl --upload-file hob.jpg "http://localhost:8080/api/notes/hob.jpg?title=The%20hob&section=photos"
```

`section` is `notes`, `drawings`, `pictures`, `photos` or `baselines`. Add `&outOfDate=true` to mark one as old.
A Markdown note can link to another by its name, such as `[The hob](hob.jpg)`.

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
| `GET`, `POST /api/products` | List or add products |
| `PUT`, `DELETE /api/products/{id}` | Change or remove a product |
| `GET /api/notes` | List the notes, drawings and photos, without their content |
| `GET`, `PUT`, `DELETE /api/notes/{name}` | Read, add or replace, or remove one |
| `POST /api/products/read` | Read the details from a link to a product, or from a page's text, without saving |

## Scan your kitchen

You need a Mac with Xcode 16 or later, and an iPhone Pro with LiDAR running iOS 17 or later.

**1. Let the phone reach the API.** The API has no sign-in, so while this is on, anyone on your network
can read and change your rooms. Only do it on your own Wi-Fi.

```bash
echo "KITCHEN_BIND=0.0.0.0" >> .env
echo "KITCHEN_HOST=$(scutil --get LocalHostName).local" >> .env
docker compose up --build --detach
echo "Enter this in the app: http://$(scutil --get LocalHostName).local:8080"
```

To turn it off again, delete those two lines from `.env` and run `docker compose up --detach`.

**2. Install the app.** Find your team ID under Membership at <https://developer.apple.com/account>, then:

```bash
echo "DEVELOPMENT_TEAM = YOUR_TEAM_ID" > ios/Local.xcconfig   # git ignores this file
open ios/KitchenScanner.xcodeproj
```

Connect the iPhone, choose it at the top of the Xcode window, and press Run. The phone may ask you to
turn on Developer Mode first.

**3. Scan, check and send.** Walk slowly round the room, then tap Done. Compare the measurements with a
tape measure and correct any that are off. Enter the address from step 1 and send. If the scan comes
out wrong, use **Share the raw scan** to keep the original, so that the conversion can be fixed without
scanning again.

The app joins the scanned walls into one closed outline. It turns curved walls into straight ones, and
it can go wrong if the scan strays into another room, so stay inside the kitchen.

## Test it

You need the .NET 10 SDK and a PostgreSQL to test against. The tests add rooms, so use a throwaway one:

```bash
docker run --rm --detach --name kitchen-test-db --publish 127.0.0.1:5433:5432 \
  --env POSTGRES_USER=kitchen --env POSTGRES_HOST_AUTH_METHOD=trust postgres:18-alpine
ConnectionStrings__Kitchen="Host=localhost;Port=5433;Username=kitchen;Database=kitchen" \
  dotnet test --solution Kitchen.slnx
docker stop kitchen-test-db
```

The planner is in `web/` and needs Node 24. `npm run dev` reloads as you edit, and uses the API in Docker.

```bash
cd web
npm ci
npm test
npm run dev      # http://localhost:5173
```

GitHub Actions doesn't build the iPhone app. On a Mac, `./scripts/check-ios.sh` tests the scan
conversion and compiles the app.

## This repository is public

Never commit a real room, a photo, a scan or a credential. Git ignores `private/`, `scans/`, `.env`
and scan and photo file types, and CI fails if one is committed anyway. Rooms in `samples/` are invented.

The one exception is renders. Pictures drawn from the real kitchen can go in `docs/renders/`, as long as
they show no measurements.
