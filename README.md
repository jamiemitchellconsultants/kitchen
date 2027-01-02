# Kitchen

Scan a kitchen, then generate and compare design options for it. Several households can use it, each in a private group.

| Step | What it adds | Status |
| --- | --- | --- |
| 1. Foundations | Room format, API and database in Docker | Built |
| 2. Scanner | iPhone app that scans the room and sends it to your group | Built, and used on a real room |
| 3. Planner | Browser app to lay out units and see each option in 3D | Built |
| 4. Product finder | Real products, with sizes and prices, in place of generic units | Built |
| 5. Sign-in | Accounts, private groups and invitations | Built |

## Run it

You need Docker Desktop. The sample loader also needs `jq`. If you ran Kitchen before it had sign-in, read
[Coming from a version without sign-in](#coming-from-a-version-without-sign-in) first.

First give `.env` two passwords. Each line adds one only if there is none yet.

```bash
grep -qs '^POSTGRES_PASSWORD=.' .env || echo "POSTGRES_PASSWORD=$(openssl rand -hex 16)" >> .env
grep -qs '^KITCHEN_CLIENT_SECRET=.' .env || echo "KITCHEN_CLIENT_SECRET=$(openssl rand -hex 16)" >> .env
```

Then start Kitchen and load two made-up kitchens, each with two design options.

```bash
docker compose up --build --detach
./scripts/load-sample.sh
```

Open <http://localhost:8080> and sign in. These people are made up, and each has the password `example-kitchen`:

| Sign in as | They can |
| --- | --- |
| `sam@example.test` | Change "Sam's kitchen", and use **Admin** |
| `viv@example.test` | Look at "Sam's kitchen", but not change it |
| `alex@example.test` | Change "Alex's kitchen", and see nothing of Sam's |

Anyone can read that password here, so both Kitchen and its sign-in accept connections only from your own machine.
Don't open them to your network. To put Kitchen on a server, give it a Keycloak realm of its own, without these people
and without the client `kitchen-sample`.

Your data stays in Docker volumes. `docker compose down` keeps it; `docker compose down --volumes` deletes it, accounts
included. [dev/keycloak/kitchen-realm.json](dev/keycloak/kitchen-realm.json) is read only when there are no accounts yet.

### Coming from a version without sign-in

Before you update, open the old version and choose **Export** for each room. Then stop it, because it would hold port 8080:

```bash
docker compose --project-name kitchen stop
```

Its data stays in its own volume, which the new version doesn't use. Update, and follow [Run it](#run-it), which keeps the
`.env` that you have. Then sign in as Sam and choose **Import** for each file. Your products and notes don't come across.

## People and groups

Everything belongs to a **group**, such as a household. Only the people in it can see its rooms, designs, products and
notes. Each of them can **view**, can **edit**, or is the **owner**, who also decides what the others can do.

- **People** invites someone to your group, to view or to edit. You get a link to send them. It works once, for 7 days.
- **Admin** is for whoever runs the site. It invites a household, who then name a group of their own. It also
  deactivates people and gives them new passwords. Someone deactivated who owns no group can be deleted: their login, name
  and address go, and what they made stays with the group.

Whoever opens a link creates an account, or signs in with the one they have. An account without an invitation opens
nothing, and is deleted after a day.

### What the site says about itself

Anyone can open `/privacy`, which says what is kept, who can see it and how to have it deleted. These settings of the API fill
it in. All of them are optional, and anyone can read them at `/api/site`.

| Setting | What it is |
| --- | --- |
| `Site__Operator` | Who runs the site |
| `Site__Contact` | Where to write to them, such as an email address |
| `Site__Backups` | How long backups are kept, such as `6 months` |
| `Site__ScannerLink` | Where to get the iPhone app, starting with `https://`. Without it, the planner doesn't offer the app |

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
- The list on the right says when something overlaps, doesn't fit, blocks a door or window, or stands just clear of its wall.
- **Export** saves a room and all its options as a `.kitchen.json` file, and **Import** loads one. Git
  ignores these files, because they hold real measurements.

Changes save themselves.

To link to one room, use `/#room/{group}/{room}` with their ids. It opens for anyone who can see the room, once they sign in.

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
curl --upload-file hob.jpg --header "Authorization: Bearer $token" \
  "http://localhost:8080/api/groups/$group/notes/hob.jpg?title=The%20hob&section=photos"
```

[Scripts and agents](#scripts-and-agents) says where `$token` and `$group` come from.

`section` is `notes`, `drawings`, `pictures`, `photos` or `baselines`. Add `&outOfDate=true` to mark one as old.
A Markdown note can link to another by its name, such as `[The hob](hob.jpg)`.

## Rooms and options

A **room** is the measured space. A **design option** is one possible layout for it. A room can have
any number of options, and copying an option gives you a variation to change without losing the
original. [docs/room-format.md](docs/room-format.md) defines both. A group can have 50 rooms, 1,000 products and 1,000 notes,
and each room 200 options.

These paths are all under `/api/groups/{group}`. While you are signed in,
<http://localhost:8080/openapi/v1.json> describes them, and the ones for people, invitations and admins.

| Request | Does |
| --- | --- |
| `GET`, `POST /rooms` | List or add rooms |
| `POST /rooms?id={id}` | Add a room under an id of your own. Sending it again gives back the one that is there. With anything else in it, or if the id is in use elsewhere, you get a 409 |
| `GET`, `PUT`, `DELETE /rooms/{id}` | Read, correct or delete a room and its options |
| `PUT /rooms/{id}/scan` | Update a room from a corrected scan. Its services and options stay, and so does the hinge of a door that is still on the same wall and overlaps where it was. Send the `updatedAt` that you last saw as `seen`. If the room has changed since, nothing is saved and you get a 409 with the `code` `changed` and the time as `changedAt`, unless the scan would leave the room as it is |
| `GET`, `POST /rooms/{id}/options` | List or add options for a room |
| `GET`, `PUT`, `DELETE /options/{id}` | Read, change or delete an option |
| `POST /options/{id}/copy` | Copy an option under a new name |
| `GET`, `POST /products` | List or add products |
| `PUT`, `DELETE /products/{id}` | Change or remove a product |
| `GET /notes` | List the notes, drawings and photos, without their content |
| `GET`, `PUT`, `DELETE /notes/{name}` | Read, add or replace, or remove one |
| `POST /products/read` | Read the details from a link to a product, or from a page's text, without saving |

## Scripts and agents

A script or an AI agent sends a token from Keycloak, as `Authorization: Bearer …`. It acts for the person who signed in,
in their groups, and never does more than they can. Four clients can ask for one:

| Client | For | Scopes |
| --- | --- | --- |
| `kitchen-agent` | An AI agent | `kitchen:view` to look at designs, products and notes, or `kitchen:edit` to change designs and add products, notes and photos too. It can't delete anything, lock a design or replace a note. |
| `kitchen-scripts` | Your own scripts | `kitchen:all`, for everything in the table above |
| `kitchen-scanner` | The iPhone app | `kitchen:rooms`, to look at rooms, add them and correct them, and nothing else |
| `kitchen-sample` | `scripts/load-sample.sh`, and trying things on your own machine | `kitchen:all`, with a password and no browser |

The quickest way to try the API is as one of the example people:

```bash
token=$(curl -fsS http://localhost:8081/realms/kitchen/protocol/openid-connect/token \
  --data grant_type=password --data client_id=kitchen-sample --data scope=kitchen:all \
  --data username=sam@example.test --data password=example-kitchen | jq -r .access_token)
group=$(curl -fsS --header "Authorization: Bearer $token" http://localhost:8080/api/me | jq -r '.groups[0].id')
```

The others sign in through the browser. They use the authorization code flow with PKCE (`S256`). `kitchen-agent` and
`kitchen-scripts` come back to `http://localhost:<any port>/callback`, and `kitchen-scanner` to the app. The addresses to use are in
<http://localhost:8081/realms/kitchen/.well-known/openid-configuration>. A token lasts 5 minutes. Ask for the scope
`offline_access` too, and the refresh token renews it for as long as it is used at least every 30 days.

## Scan your kitchen

You need a Mac with Xcode 16 or later, and an iPhone Pro with LiDAR running iOS 17 or later. To send a room you also need
a Kitchen that the phone can reach over https. Without one, the app can still share a room as a file.

**1. Install the app.** Find your team ID under Membership at <https://developer.apple.com/account>. Put it here with the
addresses of your Kitchen and of its Keycloak realm, leaving out `https://`, because `//` starts a comment in this file. Git
ignores the file.

```bash
cat > ios/Local.xcconfig <<'END'
DEVELOPMENT_TEAM = YOUR_TEAM_ID
KITCHEN_SITE = kitchen.example.test
KITCHEN_REALM = auth.example.test/realms/kitchen
END
open ios/KitchenScanner.xcodeproj
```

Connect the iPhone, choose it at the top of the Xcode window, and press Run. The phone may ask you to
turn on Developer Mode first.

To try it without a phone, use `localhost:8080` and `localhost:8081/realms/kitchen`, and run it in the simulator on the Mac
that runs Kitchen. The simulator can't scan, so choose **Try an example room**.

**2. Scan and check.** Walk slowly round the room, then tap Done. Compare the measurements with a tape measure and correct
any that are off.

**3. Send.** Press **Send** and sign in. The app can read, add and correct rooms, and nothing else. You stay signed in for as long
as you use it at least every 30 days. **Open in Kitchen** then opens the room in the planner, where you sign in separately.

If you correct the scan and send it again, the app asks whether to update the room or to save a new one. Updating changes the
walls, doors, windows and height. Services, door hinges and designs stay as they are in Kitchen. If someone changed the room
in Kitchen since you sent it, the app says so first. A fresh scan is always a new room.

**Share the room file** gives you a file for **Import** in the planner instead. If the scan comes out wrong, use **Share the
raw scan** to keep the original, so that the conversion can be fixed without scanning again.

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

The planner is in `web/` and needs Node 24. `npm run dev` opens it at <http://localhost:5173>, reloads as you edit, and uses the API in Docker.

```bash
cd web
npm ci
npm test
npm run dev
```

GitHub Actions doesn't build the iPhone app. On a Mac, `./scripts/check-ios.sh` tests the scan
conversion and the upload script, compiles the app, and checks that it has what Apple needs.

## Put the scanner on TestFlight

TestFlight gives the app to people without a cable. Each build works for 90 days. You need a place in the Apple Developer
Program, the app's ID and the app itself in App Store Connect, and a group of testers there. In Xcode's settings, sign in
under Accounts. `ios/Local.xcconfig` needs the three settings above, with addresses that answer over https. Then, on a clean
and up-to-date `main`:

```bash
./scripts/testflight.sh
```

It runs `check-ios.sh`, builds, signs and uploads, and then says what is left to press. `--dry-run` signs the app too, but
uploads nothing and changes nothing at Apple. It works on any branch, once Xcode has the certificate and the profile.

## This repository is public

Never commit a real room, a photo, a scan or a credential. Git ignores `private/`, `scans/`, `.env`
and scan and photo file types, and CI fails if one is committed anyway. Rooms in `samples/` are invented.

The one exception is renders. Pictures drawn from the real kitchen can go in `docs/renders/`, as long as
they show no measurements.
