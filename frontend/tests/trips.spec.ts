import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { Vehicle } from "../src/features/fleet/vehicle-model";
import { emptyStop, emptyTrip, toBody, toForm, tripLoad, validateTrip, type Trip, type TripFormValue } from "../src/features/trips/trip-model";
import { backend, problem } from "./backend";

const uuid = (tail: string) => `019b0000-0000-7000-8000-0000000000${tail}`;
const id = uuid("e1");
const vehicle: Vehicle = {
  id: uuid("d1"), version: "2", driverId: uuid("01"), active: true, bodyKind: "Box",
  interior: { lengthMm: 5000, widthMm: 2000, heightMm: 2000 }, door: { leftMm: 0, bottomMm: 0, widthMm: 2000, heightMm: 2000 },
  exterior: { lengthMm: 8500, widthMm: 2550, heightMm: 3600 }, maxPayloadKg: "5000.000", maxGrossKg: "12000.000", tareKg: "6500.000",
  supports: [], operatingRange: null, tags: [],
};
const places = {
  Moscow: { location: { latitude: 55.75, longitude: 37.62 }, displayAddress: "Москва, Складская улица, 1", timeZoneId: "Europe/Moscow" },
  Vladimir: { location: { latitude: 56.13, longitude: 40.41 }, displayAddress: "Владимир, стоянка", timeZoneId: "Europe/Moscow" },
  Samara: { location: { latitude: 53.2, longitude: 50.15 }, displayAddress: "Самара, Заводское шоссе, 5", timeZoneId: "Europe/Samara" },
};
const departure = "2027-03-01T06:00:00Z";
const latestEnd = "2027-03-02T16:00:00Z";
const whole = { start: departure, end: latestEnd };
const draft: Trip = {
  id, version: "1", driverId: uuid("01"), vehicleId: vehicle.id, state: "Draft", vehicleVersion: null, plan: null, packing: null, commitments: [],
  onboard: [], base: null, input: {
    vehicleId: vehicle.id, departure, latestEnd, maxExtraMeters: "50500", maxExtraSeconds: "7200", frozenHorizonSeconds: "1800",
    unavailable: [{ start: "2027-03-01T19:00:00Z", end: "2027-03-02T03:00:00Z" }],
    costs: { litersPer100Km: "31.50", rubPerLiter: null, operatingRubPerKm: null, drivingRubPerHour: null, serviceWaitRubPerHour: null },
    stops: [
      { id: uuid("a1"), kind: "Start", visit: { place: places.Moscow, window: whole, serviceSeconds: "0" } },
      { id: uuid("a2"), kind: "Break", visit: { place: places.Vladimir, window: { start: "2027-03-01T09:00:00Z", end: "2027-03-01T12:00:00Z" }, serviceSeconds: "2700" } },
      { id: uuid("a3"), kind: "End", visit: { place: places.Samara, window: whole, serviceSeconds: "0" } },
    ],
  },
};
const times = [[departure, departure], ["2027-03-01T09:10:00Z", "2027-03-01T09:55:00Z"], ["2027-03-02T07:00:00Z", "2027-03-02T07:00:00Z"]];
const planned = (completed = 0): Trip => ({
  ...draft, version: String(2 + completed), state: "Planned", vehicleVersion: "2", plan: {
    version: "1",
    stops: draft.input.stops.map((stop, index) => ({
      arrival: times[index][0], departure: times[index][1],
      stop: { ...stop, id: stop.id!, state: index < completed ? "Completed" : "Pending", cargoId: null, orderId: null, actualAt: index < completed ? times[index][1] : null },
    })),
    capacity: [{ fromStopId: uuid("a1"), toStopId: uuid("a2"), remainingKg: "5000.000", remainingM3: "20.000" },
      { fromStopId: uuid("a2"), toStopId: uuid("a3"), remainingKg: "2000.000", remainingM3: "2.000" }],
    route: {
      lines: [[places.Moscow.location, { latitude: 55.9, longitude: 39 }, places.Vladimir.location], [places.Vladimir.location, places.Samara.location]],
      legs: [{ distanceMeters: "190000", drivingSeconds: "11400" }, { distanceMeters: "880500", drivingSeconds: "50400" }],
      total: { distanceMeters: "1070500", drivingSeconds: "61800" }, territory: "Unknown", hasFerry: false, hasToll: true, knownTollCost: null,
      providerRevision: "test", dataset: null, warnings: ["TruckLengthAndWidthNotVerified"],
    },
  },
});
const answer = (trip: Trip) => ({ json: trip, headers: { ETag: `"${trip.version}"` } });

test("the form keeps exact values of a trip", () => {
  const form = toForm(draft);
  expect(validateTrip(form)).toEqual({});
  expect(form).toMatchObject({ departure: "2027-03-01T09:00", latestEnd: "2027-03-02T20:00", extraKm: "50,5" });
  expect(form.stops.map(stop => stop.windowed)).toEqual([false, true, false]);
  const body = toBody(form);
  expect(body.costs?.litersPer100Km).toBe("31.5");
  const plain = (value: unknown) => JSON.parse(JSON.stringify(value).replaceAll(".000Z", "Z")) as unknown;
  expect(plain({ ...body, costs: null })).toEqual({ ...draft.input, costs: null });
});

test("validation follows the rules of the server", () => {
  const form = toForm(draft);
  const errors = (change: Partial<TripFormValue>) => Object.keys(validateTrip({ ...form, ...change }));
  const stop = (change: Partial<TripFormValue["stops"][number]>) => ({ stops: form.stops.map((item, index) => index === 1 ? { ...item, ...change } : item) });
  const [rest] = form.unavailable;
  expect(errors({ vehicleId: "" })).toEqual(["vehicleId"]);
  expect(errors({ latestEnd: "2027-03-01T09:30" })).toContain("latestEnd");
  expect(errors({ latestEnd: "2028-03-02T20:00" })).toEqual(["latestEnd"]);
  expect(errors(stop({ serviceMinutes: "0" }))).toEqual(["stops[1].visit.serviceSeconds"]);
  expect(errors(stop({ kind: "Waypoint", serviceMinutes: "0" }))).toEqual([]);
  expect(errors(stop({ end: "2027-03-01T08:00", start: "2027-03-01T07:00" }))).toEqual(["stops[1].visit.window"]);
  expect(errors(stop({ latitude: "" }))).toEqual(["stops[1].visit.place.displayAddress"]);
  expect(errors({ unavailable: [rest, { ...rest, key: "2", start: "2027-03-02T05:00", end: "2027-03-02T07:00" }] })).toEqual(["unavailable[1]"]);
  expect(errors({ costs: { ...form.costs, rubPerLiter: "65,555" } })).toEqual(["costs.rubPerLiter"]);
  expect(Object.keys(validateTrip({ ...emptyTrip(), stops: [emptyStop("Start"), emptyStop("End")] }))).toHaveLength(5);
});

test("load follows the current leg of a moving truck", () => {
  expect(tripLoad(draft, vehicle)).toBeUndefined();
  expect(tripLoad(planned(), vehicle)).toEqual({ percent: 90, freeKg: "2000.000", freeM3: "2.000" });
  expect(tripLoad({ ...planned(1), state: "Active" }, vehicle)?.percent).toBe(0);
  expect(tripLoad({ ...planned(2), state: "Active" }, vehicle)?.percent).toBe(90);
  expect(tripLoad(planned(), { ...vehicle, interior: null })).toEqual({ percent: 60, freeKg: "2000.000", freeM3: undefined });
});

test("a trip is created with a point picked on the map", async ({ page, context }) => {
  let sent: Trip["input"] | undefined;
  await backend(context, {
    handle: (route, call) => {
      if (call === "GET /vehicles/mine") return route.fulfill({ json: { items: [vehicle, { ...vehicle, id: uuid("d2"), active: false }], nextCursor: null } });
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
      if (call === `GET /trips/${id}`) return route.fulfill(answer(draft));
      if (call === "GET /geo/suggestions") {
        return route.fulfill({ json: [{ point: places.Moscow.location, label: places.Moscow.displayAddress, countryCode: "ru", region: "Москва", kind: "building", confidence: 1, timeZoneId: "Europe/Moscow", providerPlaceId: "1" }] });
      }
      if (call === "GET /geo/reverse") {
        return route.fulfill({ json: { point: places.Samara.location, label: places.Samara.displayAddress, countryCode: "ru", region: null, kind: "building", confidence: 1, timeZoneId: "Europe/Samara", providerPlaceId: "2" } });
      }
      if (call !== "POST /trips") return undefined;
      sent = route.request().postDataJSON() as Trip["input"];
      return route.fulfill({ status: 201, ...answer(draft) });
    },
  });
  await page.goto("/carrier/trips/new");
  await page.getByRole("button", { name: "Сохранить" }).click();
  const start = page.getByRole("group", { name: "Старт" });
  const end = page.getByRole("group", { name: "Финиш" });
  await expect(start.getByLabel("Адрес", { exact: true })).toBeFocused();
  await start.getByLabel("Адрес", { exact: true }).fill("Складская");
  await page.getByRole("button", { name: places.Moscow.displayAddress }).click();
  await start.getByLabel("Выезд").fill("2027-03-01T09:00");
  await end.getByRole("button", { name: "Указать на карте" }).click();
  await expect(end.getByText("Подложка карты недоступна")).toBeVisible();
  await end.getByRole("region", { name: "Выбор точки на карте" }).click({ position: { x: 200, y: 150 } });
  await expect(end.getByLabel("Адрес", { exact: true })).toHaveValue(places.Samara.displayAddress);
  await end.getByLabel("Закончить не позже").fill("2027-03-02T20:00");
  await page.getByRole("button", { name: "Добавить отдых" }).click();
  await page.getByRole("button", { name: "Удалить остановку 2" }).click();
  await page.getByRole("button", { name: "Сохранить" }).click();
  await expect(page).toHaveURL(`/carrier/trips/${id}`);
  expect(sent).toMatchObject({ vehicleId: vehicle.id, departure: "2027-03-01T06:00:00.000Z", latestEnd: "2027-03-02T16:00:00.000Z", maxExtraMeters: "50000" });
  expect(sent!.stops.map(stop => [stop.id, stop.kind, stop.visit.place.timeZoneId])).toEqual([[null, "Start", "Europe/Moscow"], [null, "End", "Europe/Samara"]]);
  expect(sent!.stops[1].visit.place.location.latitude).not.toBe(places.Samara.location.latitude);
});

test("a trip goes from a draft to the finish", async ({ page, context }) => {
  let trip = draft;
  let refuse = true;
  let base: unknown;
  await context.grantPermissions(["geolocation"]);
  await context.setGeolocation({ latitude: 55.9, longitude: 39 });
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /trips/${id}`) return route.fulfill(answer(trip));
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: false }, headers: { ETag: '"2"' } });
      const action = call.replace(`POST /trips/${id}/`, "");
      if (action === call) return undefined;
      expect(route.request().headers()["if-match"]).toBe(`"${trip.version}"`);
      if (action === "plan" && refuse) {
        refuse = false;
        return problem(route, 422, "NoRoute");
      }
      const version = String(Number(trip.version) + 1);
      if (action === "plan") trip = planned();
      else if (action === "activate") trip = { ...trip, version, state: "Active" };
      else if (action === "finish") trip = { ...trip, version, state: "Completed" };
      else if (action === "replan") {
        base = (route.request().postDataJSON() as { base: unknown }).base;
        trip = { ...trip, version };
      } else {
        const done = trip.plan!.stops.findIndex(({ stop }) => action === `stops/${stop.id}/complete`);
        trip = { ...planned(done + 1), version, state: "Active", base: { location: places.Moscow.location, at: "2099-01-01T00:00:00.123456Z" } };
      }
      return route.fulfill(answer(trip));
    },
  });
  await page.goto(`/carrier/trips/${id}`);
  await expect(page.getByText("администратор должен одобрить")).toBeVisible();
  await page.getByRole("button", { name: "Построить маршрут" }).click();
  await expect(page.getByText("не укладывается в заданное время")).toBeVisible();
  await page.getByRole("button", { name: "Построить маршрут" }).click();
  await expect(page.getByText("1 071 км")).toBeVisible();
  await expect(page.getByText("17 ч 10 мин")).toBeVisible();
  await expect(page.getByText("90%")).toBeVisible();
  await expect(page.locator("path.map-line")).toHaveCount(2);

  const confirm = (name: string) => page.getByRole("dialog").getByRole("button", { name, exact: true }).click();
  await page.getByRole("button", { name: "Начать рейс" }).click();
  await confirm("Начать");
  const complete = async (kind: string) => {
    await page.getByRole("button", { name: "Отметить остановку" }).click();
    await expect(page.getByRole("dialog", { name: `${kind}: готово?` })).toBeVisible();
    await confirm("Готово");
  };
  await complete("Старт");
  await expect(page.getByText("Отмечено")).toHaveCount(1);
  await page.getByRole("button", { name: "Я в другом месте" }).click();
  await page.getByRole("button", { name: "Определить автоматически" }).click();
  await page.getByRole("button", { name: "Пересчитать отсюда" }).click();
  await expect(page.getByRole("button", { name: "Я в другом месте" })).toBeEnabled();
  // The server rejects a position older than the last mark, whose microseconds JavaScript cannot read.
  expect(base).toEqual({ location: { latitude: 55.9, longitude: 39 }, at: "2099-01-01T00:00:00.124Z" });
  await complete("Отдых");
  await complete("Финиш");
  await page.getByRole("button", { name: "Завершить рейс" }).click();
  await expect(page.getByText("Завершён")).toBeVisible();
  await expect(page.getByRole("button", { name: "Отменить рейс" })).toHaveCount(0);
});

test("map tiles use the public key and the site origin", async ({ page, context }) => {
  await backend(context, { handle: (route, call) => call === `GET /trips/${id}` ? route.fulfill(answer(planned()))
    : route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } }) });
  await context.route("**/runtime-config", route => route.fulfill({ json: { tilesKey: "public-test-key" } }));
  const tiles: { url: string; referer?: string }[] = [];
  await context.route("https://maps.geoapify.com/**", route => {
    tiles.push({ url: route.request().url(), referer: route.request().headers().referer });
    return tiles.length > 3 ? route.abort() : route.fulfill({ contentType: "image/svg+xml", body: '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"/>' });
  });
  await page.goto(`/carrier/trips/${id}`);
  await expect(page.getByRole("link", { name: "OpenStreetMap contributors" })).toBeVisible();
  await expect(page.getByText("Подложка карты недоступна")).toBeVisible();
  expect(tiles[0].url).toContain("apiKey=public-test-key");
  expect(tiles[0].referer).toBe(`${new URL(page.url()).origin}/`);
});

async function checkPage(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(results.violations).toEqual([]);
}
for (const path of ["/carrier/trips", "/carrier/trips/new", `/carrier/trips/${id}`, `/carrier/trips/${id}/edit`]) {
  test(`${path} fits 1280 px and passes accessibility checks`, async ({ page, context }) => {
    await page.setViewportSize({ width: 1280, height: 800 });
    const item = { id, vehicleId: vehicle.id, version: "1", state: "Draft", departure, latestEnd, origin: places.Moscow.displayAddress, destination: places.Samara.displayAddress };
    await backend(context, {
      handle: (route, call) => call === "GET /trips/mine" ? route.fulfill({ json: { items: [item, { ...item, id: uuid("e2"), state: "Cancelled" }], nextCursor: null } })
        : call === "GET /vehicles/mine" ? route.fulfill({ json: { items: [vehicle], nextCursor: null } })
        : call === `GET /vehicles/${vehicle.id}` ? route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } })
        : call === `GET /trips/${id}` ? route.fulfill(answer(planned())) : undefined,
    });
    await page.goto(path);
    if (path.endsWith("new") || path.endsWith("edit")) {
      await page.getByText("Расходы на дорогу").click();
      await page.getByRole("button", { name: "Указать на карте" }).first().click();
      await expect(page.getByText("Подложка карты недоступна")).toBeVisible();
    } else await expect(page.getByText("Фургон, 5 000 кг").first()).toBeVisible();
    await checkPage(page);
  });
}
