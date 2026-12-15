import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { editBody, emptyStop, emptyTrip, toBody, toForm, tripLoad, validateTrip, type Trip, type TripFormValue } from "../src/features/trips/trip-model";
import { backend, problem } from "./backend";
import { departure, draft, id, latestEnd, places, planned, uuid, vehicle } from "./trip-data";

const answer = (trip: Trip) => ({ json: trip, headers: { ETag: `"${trip.version}"` } });

test("the form keeps exact values of a trip", () => {
  const form = toForm(draft);
  expect(validateTrip(form)).toEqual({});
  expect(form).toMatchObject({ departure: "2027-03-01T09:00", latestEnd: "2027-03-02T20:00", extraKm: "50,5" });
  expect(form.stops.map(stop => stop.windowed)).toEqual([false, true, false]);
  const body = toBody(form);
  expect(body.costs?.litersPer100Km).toBe("31.5");
  const plain = (value: unknown) => JSON.parse(JSON.stringify(value).replaceAll(".000Z", "Z")) as unknown;
  expect(plain({ ...body, costs: null })).toEqual({ ...draft.input, costs: null, finishMode: "Fixed", maxFinishDistanceKm: 50 });
  expect(plain(editBody(form, form, draft.input, new Set()))).toEqual(draft.input);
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
  for (const searchRadiusKm of ["1", "25", "100", "500"]) expect(errors({ searchRadiusKm })).toEqual([]);
  for (const searchRadiusKm of ["", "0", "-1", "501", "1.5", "abc"]) {
    expect(errors({ searchRadiusKm })).toEqual(["searchRadiusKm"]);
  }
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
  await expect(page.getByLabel("Радиус поиска грузов, км")).toHaveValue("25");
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
  await page.getByLabel("Радиус поиска грузов, км").fill("100");
  await page.getByLabel("Допустимый дополнительный пробег, км").fill("85,5");
  await page.getByLabel("Допустимое дополнительное время, мин").fill("95");
  await page.getByLabel("Защитный интервал маршрута, мин").fill("15");
  await page.getByRole("button", { name: "Сохранить" }).click();
  await expect(page).toHaveURL(`/carrier/trips/${id}`);
  expect(sent).toMatchObject({ vehicleId: vehicle.id, departure: "2027-03-01T06:00:00.000Z",
    latestEnd: "2027-03-02T16:00:00.000Z", maxExtraMeters: "85500", searchRadiusKm: 100,
    finishMode: "Fixed", maxFinishDistanceKm: 50,
    maxExtraSeconds: "5700", frozenHorizonSeconds: "900" });
  expect(sent!.stops.map(stop => [stop.id, stop.kind, stop.visit.place.timeZoneId])).toEqual([[null, "Start", "Europe/Moscow"], [null, "End", "Europe/Samara"]]);
  expect(sent!.stops[1].visit.place.location.latitude).not.toBe(places.Samara.location.latitude);
});

test("the full edit form changes radius and finish settings independently", async ({ page, context }) => {
  let trip = { ...draft, input: { ...draft.input, searchRadiusKm: 100 } };
  await backend(context, { handle: (route, call) => {
    if (call === "GET /vehicles/mine") return route.fulfill({ json: { items: [vehicle], nextCursor: null } });
    if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
    if (call === `GET /trips/${id}`) return route.fulfill(answer(trip));
    if (call !== `PATCH /trips/${id}`) return undefined;
    expect(route.request().headers()["if-match"]).toBe('"1"');
    const input = { ...draft.input, searchRadiusKm: 1, finishMode: "Flexible" as const, maxFinishDistanceKm: 32 };
    expect(route.request().postDataJSON()).toEqual(input);
    trip = { ...trip, version: "2", input };
    return route.fulfill(answer(trip));
  } });
  await page.goto(`/carrier/trips/${id}/edit`);
  const field = page.getByLabel("Радиус поиска грузов, км");
  await expect(field).toHaveValue("100");
  await field.fill("101.5");
  await page.getByRole("button", { name: "Сохранить", exact: true }).click();
  await expect(field).toBeFocused();
  await expect(page.getByText("Введите целое число от 1 до 500 км.")).toBeVisible();
  await field.fill("1");
  const finishMode = page.getByLabel("Режим завершения рейса");
  await expect(finishMode).toHaveValue("Fixed");
  await finishMode.selectOption("Flexible");
  await page.getByLabel("Максимальное удаление финиша, км").fill("32");
  await page.getByRole("button", { name: "Сохранить", exact: true }).click();
  await expect(page.getByText("Радиус поиска", { exact: true })).toBeVisible();
  await expect(page.getByText("1 км", { exact: true })).toBeVisible();
});

for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
  test(`a moved finish keeps the original waypoint on the map and timeline at ${width}×${height}`, async ({ page, context }) => {
    await page.setViewportSize({ width, height });
    const trip = planned();
    const finish = { ...places.Samara, location: { latitude: 53.1, longitude: 50.3 }, displayAddress: "Новая точка выгрузки" };
    const plan = trip.plan!;
    const previous = plan.stops.at(-1)!;
    plan.stops.splice(-1, 1, { ...previous, stop: { ...previous.stop, id, kind: "Waypoint" } }, {
      ...previous, arrival: "2027-03-02T08:00:00Z", departure: "2027-03-02T08:00:00Z",
      stop: { ...previous.stop, visit: { ...previous.stop.visit, place: finish } },
    });
    plan.route.lines.push([places.Samara.location, finish.location]);
    trip.input = { ...trip.input, finishMode: "Flexible" };
    await backend(context, { handle: (route, call) => {
      if (call === `GET /trips/${id}`) return route.fulfill(answer(trip));
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
      return undefined;
    } });
    await page.goto(`/carrier/trips/${id}`);
    const original = page.getByText("Первоначальная конечная точка", { exact: true }).locator("..");
    const current = page.getByText("Текущая конечная точка", { exact: true }).locator("..");
    await expect(original.getByText(places.Samara.displayAddress)).toBeVisible();
    await expect(current.getByText(finish.displayAddress)).toBeVisible();
    const label = "Обязательная остановка в первоначальной конечной точке";
    const waypoint = page.getByText(label, { exact: true }).locator("..");
    await expect(waypoint.getByText(places.Samara.displayAddress)).toBeVisible();
    const map = page.getByRole("region", { name: "Карта рейса" });
    const marker = map.getByTitle(label);
    await expect(marker).toBeVisible();
    await marker.focus();
    await expect(marker).toBeFocused();
    await expect(map.getByRole("tooltip")).toHaveText(label);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  });

  test(`early finish preserves the timeline at ${width}×${height}`, async ({ page, context }) => {
    await page.setViewportSize({ width, height });
    let trip: Trip = { ...planned(1), state: "Active" };
    const plan = trip.plan!;
    const rest = plan.stops[1];
    trip = { ...trip, plan: { ...plan, stops: [plan.stops[0], {
      ...rest, timing: { serviceStart: rest.arrival, serviceEnd: rest.departure, windowWaitSeconds: "0",
        slotWaitSeconds: "0", waitingSeconds: "0", serviceSeconds: "2700" },
    }, plan.stops[2]] } };
    const refusal = ["TripCargoOnboard", "TripOrdersOutstanding"];
    await backend(context, { handle: (route, call) => {
      if (call === `GET /trips/${id}`) return route.fulfill(answer(trip));
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
      if (call !== `POST /trips/${id}/finish-early`) return undefined;
      expect(route.request().headers()["if-match"]).toBe('"3"');
      expect(route.request().headers()["idempotency-key"]).toBeTruthy();
      const code = refusal.shift();
      if (code) return problem(route, 409, code);
      trip = { ...trip, version: "4", state: "Completed", finishedEarly: true, completedAt: departure };
      return route.fulfill(answer(trip));
    } });
    await page.goto(`/carrier/trips/${id}`);
    const button = page.getByRole("button", { name: "Досрочно завершить рейс", exact: true });
    const dialog = page.getByRole("dialog", { name: "Досрочно завершить рейс?" });
    const confirm = async () => {
      await button.click();
      await expect(dialog.getByText("ожидающие отклики закроются", { exact: false })).toBeVisible();
      await dialog.getByRole("button", { name: "Досрочно завершить", exact: true }).click();
    };
    await button.click();
    await dialog.getByRole("button", { name: "Отмена" }).click();
    await expect(button).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    await confirm();
    await expect(page.getByRole("alert").filter({ hasText: "в кузове есть груз" })).toBeVisible();
    await confirm();
    await expect(page.getByRole("alert").filter({ hasText: "есть невыполненные заказы" })).toBeVisible();
    await confirm();
    await expect(page.getByText("Завершён досрочно")).toBeVisible();
    await expect(page.getByText("Фактическое окончание")).toBeVisible();
    await expect(page.getByText("Фактическое выполнение", { exact: false })).toHaveCount(1);
    await expect(page.getByText("Перерыв 45 мин", { exact: false })).toBeVisible();
    await expect(page.getByText(/^Ожидание /)).toHaveCount(0);
    await expect(page.getByText("Выполнена", { exact: true })).toHaveCount(1);
    await expect(page.getByText("Не посещена", { exact: true })).toHaveCount(2);
    await expect(page.getByRole("link", { name: "Подобрать грузы" })).toHaveCount(0);
    await expect(button).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  });

  test(`an active trip edits settings in the common form at ${width}×${height}`, async ({ page, context }) => {
    await page.setViewportSize({ width, height });
    let trip: Trip = { ...planned(1), state: "Active", input: {
      ...draft.input, maxExtraSeconds: "7201", frozenHorizonSeconds: "1801",
      stops: draft.input.stops.map(stop => stop.kind === "Break"
        ? { ...stop, visit: { ...stop.visit, serviceSeconds: "15" } } : stop),
    } };
    await backend(context, { handle: (route, call) => {
      if (call === `GET /trips/${id}`) return route.fulfill(answer(trip));
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
      if (call === "GET /vehicles/mine") return route.fulfill({ json: { items: [vehicle], nextCursor: null } });
      if (call !== `PATCH /trips/${id}`) return undefined;
      expect(route.request().headers()["if-match"]).toBe('"3"');
      const input = { ...trip.input, searchRadiusKm: 500, maxExtraMeters: "70000" };
      expect(route.request().postDataJSON()).toEqual(input);
      trip = { ...trip, version: "4", input };
      return route.fulfill(answer(trip));
    } });
    await page.goto(`/carrier/trips/${id}`);
    await page.getByRole("link", { name: "Изменить", exact: true }).click();
    const field = page.getByLabel("Радиус поиска грузов, км");
    await expect(field).toHaveValue("25");
    await expect(field).toHaveAttribute("min", "1");
    await expect(field).toHaveAttribute("max", "500");
    await expect(field).toHaveAttribute("step", "1");
    await expect(page.getByLabel("На чём едете")).toBeDisabled();
    await expect(page.getByLabel("Выезд", { exact: true })).toBeDisabled();
    await expect(page.getByText("Место и время выезда закреплены после начала рейса.")).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    await field.fill("500");
    await page.getByLabel("Допустимый дополнительный пробег, км").fill("70");
    await field.press("Enter");
    await expect(page.getByText("500 км", { exact: true })).toBeVisible();
    await expect(page.getByRole("link", { name: "Изменить", exact: true })).toBeVisible();
    await expect(page.getByText("Фактическое выполнение", { exact: false })).toHaveCount(1);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  });
}

test("the server can refuse activation and link to the departure edit form", async ({ page, context }) => {
  const baseline = planned();
  const trip = { ...baseline, input: { ...baseline.input, departure: new Date(Date.now() - 60_000).toISOString() } };
  await backend(context, { handle: (route, call) => {
    if (call === `GET /trips/${id}`) return route.fulfill(answer(trip));
    if (call === "GET /vehicles/mine") return route.fulfill({ json: { items: [vehicle], nextCursor: null } });
    if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
    if (call === `POST /trips/${id}/activate`) return problem(route, 409, "TripDepartureNotReached");
    return undefined;
  } });
  await page.goto(`/carrier/trips/${id}`);
  await page.getByRole("button", { name: "Начать рейс" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Начать", exact: true }).click();
  const alert = page.getByRole("alert").filter({ hasText: "время выезда ещё не наступило" });
  await expect(alert).toContainText("время выезда ещё не наступило");
  await alert.getByRole("link", { name: "Изменить время выезда" }).click();
  await expect(page).toHaveURL(`/carrier/trips/${id}/edit`);
  await expect(page.getByLabel("Выезд", { exact: true })).toBeEnabled();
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
  await expect(page.getByText("Фактическое выполнение", { exact: false })).toHaveCount(1);
  await page.getByRole("button", { name: "Я в другом месте" }).click();
  await page.getByRole("button", { name: "Определить автоматически" }).click();
  await page.getByRole("button", { name: "Пересчитать отсюда" }).click();
  await expect(page.getByRole("button", { name: "Я в другом месте" })).toBeEnabled();
  // The server rejects a position older than the last mark, whose microseconds JavaScript cannot read.
  expect(base).toEqual({ location: { latitude: 55.9, longitude: 39 }, at: "2099-01-01T00:00:00.124Z" });
  await complete("Отдых");
  await complete("Финиш");
  await page.getByRole("button", { name: "Завершить рейс", exact: true }).click();
  await expect(page.getByText("Завершён")).toBeVisible();
  await expect(page.getByRole("link", { name: "Изменить", exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Отменить рейс" })).toHaveCount(0);
});

test("map tiles use the public key and the site origin", async ({ page, context }) => {
  await backend(context, { handle: (route, call) => call === `GET /trips/${id}` ? route.fulfill(answer(planned()))
    : route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } }) });
  await context.route("**/runtime-config", route => route.fulfill({ json: { tilesKey: "public-test-key" } }));
  const tiles: { url: string; referer?: string }[] = [];
  let network: "partial" | "offline" | "online" = "partial";
  let releaseTiles!: () => void;
  const slowTiles = new Promise<void>(resolve => { releaseTiles = resolve; });
  await context.route("https://maps.geoapify.com/**", async route => {
    tiles.push({ url: route.request().url(), referer: route.request().headers().referer });
    if (network === "offline" || network === "partial" && tiles.length === 1) return route.abort();
    if (network === "partial") await slowTiles;
    return route.fulfill({ contentType: "image/svg+xml", body: '<svg xmlns="http://www.w3.org/2000/svg" width="256" height="256"/>' });
  });
  await page.goto(`/carrier/trips/${id}`, { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("link", { name: "OpenStreetMap contributors" })).toBeVisible();
  await expect.poll(() => tiles.length).toBeGreaterThan(1);
  await expect(page.getByText("Подложка карты недоступна")).toHaveCount(0);
  releaseTiles();
  await expect(page.getByText("Часть подложки карты не загрузилась")).toBeVisible();
  expect(tiles[0].url).toContain("apiKey=public-test-key");
  expect(tiles[0].referer).toBe(`${new URL(page.url()).origin}/`);
  network = "offline";
  await page.getByRole("button", { name: "Приблизить" }).click();
  await expect(page.getByText("Подложка карты недоступна")).toBeVisible();
  network = "online";
  await page.getByRole("button", { name: "Обновить подложку" }).click();
  await expect(page.getByText(/Подложка карты недоступна|Часть подложки карты не загрузилась/)).toHaveCount(0);
  const map = page.locator(".leaflet-container");
  await expect(map.locator(".leaflet-tile-loaded").first()).toBeVisible();
  const box = (await map.boundingBox())!;
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.down();
  await page.mouse.move(box.x + box.width / 2 + 300, box.y + box.height / 2, { steps: 10 });
  await page.mouse.up();
  await expect(page.getByText(/Подложка карты недоступна|Часть подложки карты не загрузилась/)).toHaveCount(0);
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
