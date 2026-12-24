# LOG-18 — Map Test handoff

Current scope: Admin-only geocoding (Photon), OSRM routing, service-area checks, session pickup/delivery points, manual route and legs, and a proposed visit order requiring explicit Apply. WPF uses WebView2, bundled Leaflet, CARTO Voyager, warehouse-shaped pickup/delivery markers, route arrows and compact popups. The separate POI overlay is removed. Raster labels supplied by CARTO remain.

Points are temporary session objects, not warehouse records. Coordinates may be picked freely; geocoding, being inside the service area or finding a route does not verify that a place exists or permits pickup/delivery. No TransportRequest/Trip persistence, GPS, realtime traffic, AI or warehouse management is implemented.

## Local configuration and startup

Run commands from the repository root on Windows with the .NET SDK in `global.json`, Docker Desktop and WebView2 Runtime installed. Leaflet is bundled; tiles and Photon require network access. Use an existing Admin account and perform login yourself. See [authentication setup](authentication.md) for development credentials; never put real credentials in tracked configuration.

1. Create `deploy/docker/.env` from `.env.example` only if absent. Fill the PostgreSQL values and `OSRM_DATA_DIR` with your own absolute path outside this repository. Keep existing local settings.
2. That directory must contain the prepared **MLD** `hcm-region.osrm*` dataset. A downloaded PBF alone is insufficient. Dataset preparation/distribution is a separate environment responsibility; this task does not regenerate it. Compose mounts it read-only and runs `osrm-routed --algorithm mld --threads 2 /data/hcm-region.osrm`, exposing only `127.0.0.1:5001`. If using a differently named dataset, agree the command/dataset change with the team rather than copying one developer's path into shared code.
3. Start the providers:

```powershell
docker compose --env-file deploy/docker/.env -f deploy/docker/compose.yml up -d postgres osrm
docker compose --env-file deploy/docker/.env -f deploy/docker/compose.yml ps
```

PostgreSQL schema initialization applies only to a new volume. Follow [persistence guidance](persistence.md) for an existing database; do not reset its volume to run Map Test.

4. Configure the API separately. Compose `.env` is **not loaded** by `dotnet run` or WPF. Set `ConnectionStrings:DefaultConnection` to your local PostgreSQL values and `Jwt:SigningKey` using API User Secrets, following [authentication setup](authentication.md). For example, substitute local values in your own terminal:

```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=<POSTGRES_PORT>;Database=<POSTGRES_DB>;Username=<POSTGRES_USER>;Password=<local-password>" --project src/Backend/Logistics.Api
```

`appsettings.Geospatial.json` is actually loaded at lowest configuration priority. `appsettings.Geo.example.json` is a reference, not an automatically loaded local file. Normal appsettings, Development User Secrets, environment and command-line overrides have higher priority. API content root is the assembly directory; relative boundary paths resolve there. Both boundary files are copied to build/publish output. This content-root change affects API configuration generally, not just Geo.

| API setting | Current effective default |
|---|---|
| `Geo:GeocodingProvider` / `RoutingProvider` | Photon / OSRM |
| `Geo:PhotonBaseUrl` | `https://photon.komoot.io/` |
| `Geo:OsrmBaseUrl` | `http://127.0.0.1:5001/` |
| `Geo:TimeoutSeconds` | 15 seconds for Route |
| `Geo:GeocodingTimeoutSeconds` | 30 seconds, from loaded JSON |
| `Geo:GeocodingLimit` | 10 |
| Cache TTL / capacity / concurrent queries | 300 seconds / 256 entries / 16 |
| Suggestion MaxStops / TableMaxStops | 50 / 100; effective minimum is 50 |
| Table timeout / suggestion deadline / solver budget | 10 seconds / 45 seconds / 250 ms |

Existing geocoding/cache/timeouts are frozen for this handoff. Cache is process-local, normalizes trim/repeated whitespace while preserving Vietnamese accents, includes provider URL/limit in the key, coalesces concurrent identical queries and does not cache provider errors/timeouts. Restarting API empties it. Area checks happen after selection, not before displaying candidates.

5. Start the API with its HTTP launch profile:

```powershell
dotnet run --project src/Backend/Logistics.Api --launch-profile http
```

Default API URL is `https://localhost:7202/`; confirm `Now listening on:` and `/health`. Follow the [shared local setup](local-development.md), including trusting the development certificate. WPF reads `Api:BaseUrl` from the JSON beside its executable and accepts the `LOGISTICS_Api__BaseUrl` environment override. It does not load Compose `.env` or API User Secrets. Use a direct HTTPS API URL rather than an HTTP redirect for authenticated requests; keep machine-specific configuration outside the repository.

6. Configure CARTO locally, without overwriting an existing file:

```powershell
$mapConfigDirectory = 'src/Frontend/Logistics.Admin.Wpf'
if (-not (Test-Path "$mapConfigDirectory/mapsettings.local.json")) {
    Copy-Item "$mapConfigDirectory/mapsettings.local.example.json" "$mapConfigDirectory/mapsettings.local.json"
}
```

Enter your key yourself in `MapTiles:ApiKey` in `mapsettings.local.json`. Do not paste it into logs, screenshots, chat, tracked files or the URL template. Common `mapsettings.json` supplies attribution, Logistics user agent, max zoom and the provider template:

```text
https://basemaps.cartocdn.com/rastertiles/voyager/{z}/{x}/{y}.png?key={apiKey}
```

Local settings overlay common settings at WPF startup. The ignored local file is copied by a normal build but is **never automatically copied by publish**. For a future authorized publish, distribute common assets/settings and the empty example, then create the local settings next to that executable on each destination machine. Supply API BaseUrl in its output `appsettings.json`. Do not distribute one developer's key or assume a source-tree local file is read by an already built executable.

Provider changes remain configurable through an HTTPS z/x/y template and matching attribution; keep any key in the local `ApiKey` field. WebView2 sees a placeholder and the host attaches the key only to matching tile requests. The stable internal origin is `https://logistics-map.test`, with a Logistics user agent, default HTTP cache and linked OpenStreetMap/CARTO attribution. There is no prefetch, offline tile download, automatic provider fallback or continuous retry. Missing keys or tile failures produce an explicit error; use recovery after resolving the cause. A tile loading in a browser is not proof that it loads in WebView2.

7. Run WPF, log in as Admin, then open **Cấu hình hệ thống → GPS & theo dõi → Mở công cụ tính tuyến**:

```powershell
dotnet run --project src/Frontend/Logistics.Admin.Wpf/Logistics.Admin.Wpf.csproj
```

Select a geocoding result or pin a map coordinate, name it and add it to pickup/delivery. Group order is pickups then deliveries. Manual routing follows the current order. Diagnostics are under ⚙; they show safe timing/status information, not credentials.

## Boundary and service-area meaning

`data/geospatial/hcm-pre-merger-ocha2020.geojson` is exactly **one Feature with a Polygon**, derived from 24 former HCMC districts, data year **2020**, version **hcm-pre-merger-ocha2020-v1**. SHA-256:

```text
b2824166e64878dff0572582c33628ac018cf62d20e1a0d763dcdae88ecd451a
```

Full provenance is in `data/geospatial/boundary-source.json`: OCHA Regional Office for Asia and the Pacific / Government of Viet Nam, standardized/distributed by geoBoundaries / William & Mary geoLab; pinned upstream commit `9469f09`; license **Creative Commons Attribution 3.0 Intergovernmental Organisations (CC BY 3.0 IGO)**. The user accepted this snapshot for Map MVP. It **does not assert legally exact boundaries in June 2025**. Keep both original files byte-for-byte.

Validator hashes original bytes before parsing, requires source/license/version/hash metadata, then checks topology without repairing it. Direct Polygon/MultiPolygon, Feature and exactly-one-Feature FeatureCollection are supported. Empty/multi-feature collections, missing files, bad hash or invalid geometry are unavailable. Boundary vertices are included (`Covers`); hole interiors are outside. In-area=true, outside=false and unavailable=null are distinct. Standalone validate returns 503 if unavailable; Route/Suggestion can still return a route with null checks and warnings. An outside point remains routable with a warning.

## API examples and errors

All endpoints below require an Admin bearer token and completion of required password change. Use Postman's Authorization tab with a login-issued access token; never save a real token in shared collections. Named coordinates use **latitude, longitude**; OSRM and GeoJSON arrays use **longitude, latitude**. JSON examples below are illustrative DTO examples, not measurements of a real HTTP run.

| POST endpoint | Request | Successful result |
|---|---|---|
| `/api/geo/geocode` | `{"address":"Chợ Bến Thành, Hồ Chí Minh"}` | `{"candidates":[{"displayName":"<provider name>","coordinate":{"latitude":10.7725301,"longitude":106.6980365},"city":"<provider city>","country":"<provider country>"}]}` |
| `/api/geo/service-area/validate` | `{"latitude":10.7725301,"longitude":106.6980365}` | `{"coordinate":{"latitude":10.7725301,"longitude":106.6980365},"isInServiceArea":true,"warning":null,"boundaryVersion":"hcm-pre-merger-ocha2020-v1"}` |

Manual route request:

```json
{"coordinates":[{"latitude":10.7725301,"longitude":106.6980365},{"latitude":10.7725301,"longitude":106.6980365}]}
```

Compatible response shape (a zero-length same-coordinate chặng is valid):

```json
{
  "distanceMeters":0,"durationSeconds":0,
  "geometry":{"type":"LineString","coordinates":[[106.6980365,10.7725301],[106.6980365,10.7725301]]},
  "serviceAreaChecks":[
    {"coordinate":{"latitude":10.7725301,"longitude":106.6980365},"isInServiceArea":true,"warning":null,"boundaryVersion":"hcm-pre-merger-ocha2020-v1"},
    {"coordinate":{"latitude":10.7725301,"longitude":106.6980365},"isInServiceArea":true,"warning":null,"boundaryVersion":"hcm-pre-merger-ocha2020-v1"}
  ],
  "legs":[{"fromIndex":0,"toIndex":1,"distanceMeters":0,"durationSeconds":0}]
}
```

Actual geometry uses OSRM-snapped road coordinates. Manual API validates at least 2 points, finite coordinates and bounds; it currently has no DTO upper cap. WPF manual routing caps at 500; OSRM dataset/server limits may be lower. Do not describe 500 as a backend validation guarantee.

Suggestion request (`kind` is `Pickup` or `Delivery`, IDs are session visit identities):

```json
{"stops":[
  {"id":"11111111-1111-1111-1111-111111111111","kind":"Pickup","coordinate":{"latitude":10.7725301,"longitude":106.6980365}},
  {"id":"22222222-2222-2222-2222-222222222222","kind":"Delivery","coordinate":{"latitude":10.9071092,"longitude":106.7700918}}
]}
```

Response has `originalOrder`, `proposedOrder` (ID arrays), `originalRoute`, `proposedRoute` (the full RouteResponse above), `originalAreaChecks`, `proposedAreaChecks` (each `{id,check}`), `durationDeltaSeconds`, `distanceDeltaMeters`, `isImproved`, `method`, `maxStops`, `message`. Both Route objects carry their own confirmed geometry/totals/legs. Deltas are proposed minus original; negative means reduction. For two points with unchanged order, both routes/order are the same, deltas are zero and `isImproved` is false.

Suggestion rejects duplicate/empty IDs, invalid kind/coordinates, missing pickup/delivery groups, interleaved groups, all-identical coordinates and counts outside 2..50 under current settings. Distinct IDs sharing coordinates remain distinct visits. WPF intentionally selects an existing point when adding the same coordinate within one group; a pickup and delivery at one coordinate can coexist. No coordinate `Distinct` is used for routing/legs.

| Status | Meaning / verification |
|---|---|
| 400 | Invalid input: empty address, out-of-range/missing coordinate, fewer than 2 route points or invalid suggestion IDs/groups |
| 401 | Missing/expired/invalid access token |
| 403 | Driver or unmet password-change policy; no refresh for 403 |
| 422 (`NoRoute`) | Provider cannot route between points |
| 502 | Provider connection/HTTP/invalid response; safe ProblemDetails `code` |
| 504 (`Timeout`) | Provider/deadline timeout |
| 503 (`ServiceAreaUnavailable`) | Standalone area verification unavailable |

Use Bến Thành above → true, Dĩ An (`10.9071092,106.7700918`) → false, and a real boundary vertex → true. A route to Dĩ An can succeed with outside warning. Unavailable-boundary/provider-error tests use fixtures/fakes; do not corrupt shared boundary files or change frozen timeout settings just to reproduce errors.

## Route correctness and proposal limits

Route totals, geometry and `N-1` legs come from the **same OSRM Route response**. Table does not substitute for confirmed Route metrics. Leg indexes identify consecutive occurrences, even when coordinates repeat. All metrics must be finite/nonnegative; missing/extra legs fail. Allowed total difference in meters and separately seconds is `0.05 * (legCount + 1) + 0.000001`, based on independent 0.1-unit rounding of legs and Route total. No rescaling or adjustment of the final leg occurs.

Suggestion fixes the first pickup, completes all pickups before deliveries, permits changing the final delivery, and does not add a return leg. Directed Table costs choose a candidate; Route verifies the original and candidate before comparing duration, then distance for a time tie. Up to 12 points uses bounded exact search over Table costs; larger inputs use a bounded heuristic. Neither guarantees global optimality over all actual Route results. Default solver budget is 250 ms, overall deadline 45 seconds; unavailable edges are not zero-cost edges. Time is estimated driving time, with no live traffic, arrival schedule or loading/unloading time.

WPF keeps IDs/order/coordinates in request snapshots. Late results cannot overwrite changed inputs. Apply synchronizes order, markers, accepted Route and legs without another routing call. Dismiss preserves the current route. Add/delete/reorder invalidate old route/proposal; rename only updates labels. Temporary errors keep an existing route and its corresponding legs for the same snapshot. Legs are folded by default, with short labels/tooltips and km/minutes derived from meters/seconds. Arrows follow actual geometry and clean up on route removal/reload; no POI data fetch occurs.

Clearing the search box cancels/versions the request and clears candidates, so a late result cannot restore them. Shared WPF session refresh affects authenticated account operations too: see [authentication guidance](authentication.md). Reauthentication/refresh failures preserve Map Test points and current route.

## Tests and future integration

```powershell
dotnet build Logistics.sln
dotnet test Logistics.sln
node --test tests/Logistics.UnitTests/Geospatial/map-render.test.cjs tests/Logistics.UnitTests/Geospatial/map-visuals.test.cjs
git diff --check
```

Node tests are fake DOM/Leaflet tests, not a real WebView2 session. API integration tests use TestServer, synthetic authentication and fake providers; boundary tests use the actual packaged dataset. PostgreSQL mapping tests skip without `LOGISTICS_TEST_DATABASE`, which must refer to a dedicated `test_*` or `entity_sync_*` database initialized per persistence guidance. Never use the project database for these tests.

Future modules should reuse `GeoApplicationService`, `RouteSuggestionService`, `IGeocodingService`, `IRoutingService`, `IServiceAreaValidator`, `IRouteCostMatrixService` and Contracts DTOs, mapping their own persistent stop identities deliberately. Map session IDs/warehouse-shaped icons are not persistent warehouse/Trip entities. Persistence, permissions and integration business decisions belong to future tasks.
