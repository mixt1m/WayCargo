import AxeBuilder from "@axe-core/playwright";
import { expect, test, type BrowserContext, type Page, type Route } from "@playwright/test";
import type { components } from "../src/api/generated/waycargo-v1";
import { backend, problem, profile } from "./backend";
import { cargo, cargoId } from "./cargo-data";
import { id as tripId, planned, uuid, vehicle } from "./trip-data";

type Schemas = components["schemas"];
type Sample = Schemas["GpsSample"];
type State = Schemas["OrderState"];
const here = { latitude: 55.9, longitude: 39.1, accuracy: 12 };

async function carrier(context: BrowserContext, gps: (route: Route, samples: Sample[]) => Promise<void>) {
  const trip = { ...planned(1), state: "Active" as const };
  const done = { ...planned(3), state: "Active" as const };
  let finished = false;
  await context.grantPermissions(["geolocation"]);
  await context.setGeolocation(here);
  return backend(context, {
    handle: (route, call) => {
      if (call === `POST /trips/${tripId}/gps/batches`) return gps(route, (route.request().postDataJSON() as { samples: Sample[] }).samples);
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
      if (call === `POST /trips/${tripId}/finish`) return route.fulfill({ json: { ...done, state: "Completed" }, headers: { ETag: '"9"' } });
      if (call === `GET /trips/${tripId}`) {
        const json = finished ? done : trip;
        finished = true;
        return route.fulfill({ json, headers: { ETag: '"3"' } });
      }
      return route.fulfill({ json: { items: [], nextCursor: null } });
    },
  });
}
const received = (route: Route, samples: Sample[]) => route.fulfill({ json: { inserted: samples.length, duplicates: 0 } });
const share = (page: Page) => page.getByRole("button", { name: "Передавать" }).click();
const indicator = (page: Page) => page.getByRole("banner").getByRole("link", { name: /Местоположение|Передача/ });

test("a driver shares the position across pages and keeps the points of a failed batch", async ({ page, context }) => {
  const batches: Sample[][] = [];
  await page.clock.install();
  await carrier(context, (route, samples) => {
    batches.push(samples);
    return batches.length === 2 ? problem(route, 503, "ProviderUnavailable") : received(route, samples);
  });
  await page.goto(`/carrier/trips/${tripId}`);
  await expect(page.getByRole("heading", { name: "Местоположение" })).toBeVisible();
  expect(batches).toHaveLength(0);
  await share(page);
  await expect(page.getByText("Последняя отправка")).toBeVisible();
  await expect(page.locator(".map-truck")).toBeVisible();
  expect(batches[0]).toEqual([{ clientSampleId: expect.any(String), recordedAt: expect.stringMatching(/Z$/), latitude: here.latitude,
    longitude: here.longitude, accuracyMeters: here.accuracy, speedMetersPerSecond: null, headingDegrees: null }]);

  // The sharing survives the navigation inside the application.
  await page.getByRole("link", { name: "Заказы" }).click();
  await expect(page.getByRole("heading", { name: "Заказы", exact: true })).toBeVisible();
  await page.clock.runFor(10_000);
  await expect(indicator(page)).toHaveText("Местоположение не передаётся");
  await page.clock.runFor(10_000);
  await expect(indicator(page)).toHaveText("Местоположение передаётся");
  expect(batches.map(batch => batch.length)).toEqual([1, 1, 2]);
  expect(batches[2][0]).toEqual(batches[1][0]);

  await indicator(page).click();
  await page.getByRole("button", { name: "Завершить рейс", exact: true }).click();
  await expect(page.getByText("Завершён")).toBeVisible();
  await expect(indicator(page)).toHaveCount(0);
  const before = batches.length;
  await page.clock.runFor(30_000);
  expect(batches).toHaveLength(before);
});

test("sharing stops on a refusal, a denied permission and a sign-out", async ({ page, context }) => {
  let sent = 0;
  let refuse = true;
  await page.clock.install();
  await carrier(context, (route, samples) => {
    sent++;
    return refuse ? problem(route, 409, "StateConflict") : received(route, samples);
  });
  await page.goto(`/carrier/trips/${tripId}`);
  await share(page);
  await expect(page.getByText("Рейс уже не в пути")).toBeVisible();
  await expect(indicator(page)).toHaveText("Передача местоположения остановлена");
  await page.clock.runFor(30_000);
  expect(sent).toBe(1);

  refuse = false;
  await share(page);
  await expect(page.getByText("Последняя отправка")).toBeVisible();
  await page.getByRole("button", { name: "Остановить передачу" }).click();
  await page.clock.runFor(30_000);
  expect(sent).toBe(2);

  await share(page);
  await expect(page.getByText("Последняя отправка")).toBeVisible();
  await page.getByRole("button", { name: "Меню аккаунта" }).click();
  await page.getByRole("menuitem", { name: "Выйти" }).click();
  await expect(page).toHaveURL(/\/login/);
  await page.clock.runFor(30_000);
  expect(sent).toBe(3);
});

test("early finish clears a failed GPS batch and stops collecting", async ({ page, context }) => {
  let requests = 0;
  const trip = { ...planned(1), state: "Active" as const };
  await page.clock.install();
  await context.grantPermissions(["geolocation"]);
  await context.setGeolocation(here);
  await backend(context, { handle: (route, call) => {
    if (call === `GET /trips/${tripId}`) return route.fulfill({ json: trip, headers: { ETag: '"3"' } });
    if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
    if (call === `POST /trips/${tripId}/gps/batches`) {
      requests++;
      return problem(route, 503, "ProviderUnavailable");
    }
    if (call === `POST /trips/${tripId}/finish-early`) return route.fulfill({
      json: { ...trip, state: "Completed", finishedEarly: true, version: "4", completedAt: new Date().toISOString() },
      headers: { ETag: '"4"' },
    });
    return undefined;
  } });
  await page.goto(`/carrier/trips/${tripId}`);
  await share(page);
  await expect(page.getByText("Точки сохранены", { exact: false })).toBeVisible();
  expect(requests).toBe(1);
  await page.getByRole("button", { name: "Досрочно завершить рейс", exact: true }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Досрочно завершить", exact: true }).click();
  await expect(page.getByText("Завершён досрочно")).toBeVisible();
  await expect(indicator(page)).toHaveCount(0);
  await page.clock.runFor(30_000);
  expect(requests).toBe(1);
});

test("a denied permission explains what to do", async ({ page, context }) => {
  await carrier(context, received);
  await context.clearPermissions();
  await page.addInitScript(() => {
    navigator.geolocation.getCurrentPosition = (_, fail) => fail?.({ code: 1, PERMISSION_DENIED: 1 } as GeolocationPositionError);
  });
  await page.goto(`/carrier/trips/${tripId}`);
  await share(page);
  await expect(page.getByText("Браузер не разрешил")).toBeVisible();
  await expect(page.getByRole("button", { name: "Передавать" })).toBeVisible();
});

const point = (seconds: number, change: Partial<Schemas["GpsPosition"]> = {}): Schemas["GpsPosition"] => ({
  id: String(seconds), clientSampleId: uuid("c1"), recordedAt: `2027-03-01T10:00:${seconds}Z`, receivedAt: `2027-03-01T10:00:${seconds}Z`,
  location: { latitude: here.latitude, longitude: here.longitude }, accuracyMeters: 12, speedMetersPerSecond: 20, headingDegrees: 90, ...change,
});
async function shipper(context: BrowserContext, state: State, latest: () => Schemas["LatestPosition"] | 404 | 503) {
  const id = uuid("f0");
  const order: Schemas["OrderView"] = {
    applicationId: uuid("a1"), price: cargo.price, updatedAt: "2027-03-01T07:00:00Z", evidenceId: null, hasOpenDispute: false, reason: null, deliveredAt: null,
    cargoTitle: cargo.title, contact: { displayName: "Борис Второй", phone: null },
    order: { id, version: "3", cargoId, tripId, vehicleId: uuid("d1"), driverId: uuid("d9"), shipperId: profile.id, state, confirmedAt: "2027-02-28T07:00:00Z", endedAt: null },
  };
  const { calls } = await backend(context, {
    handle: (route, call) => {
      if (call.endsWith("/tracking/latest")) {
        const answer = latest();
        return typeof answer === "number" ? problem(route, answer, answer === 404 ? "NotFound" : "ProviderUnavailable") : route.fulfill({ json: answer });
      }
      return route.fulfill({ headers: { ETag: '"3"' }, json: call === `GET /orders/${id}` ? order : call === `GET /cargo/${cargoId}` ? cargo
        : call.endsWith("/reviews") ? { items: [], nextCursor: null, count: "0", average: null } : { items: [], nextCursor: null } });
    },
  });
  return { url: `/shipper/orders/${id}`, polls: () => calls.filter(call => call.endsWith("/tracking/latest")).length };
}

test("a shipper follows the truck and loses it when the access ends", async ({ page, context }) => {
  let latest: Schemas["LatestPosition"] | 404 | 503 = { position: null, isStale: false, staleAfterSeconds: 60 };
  await page.clock.install();
  await page.setViewportSize({ width: 1280, height: 800 });
  const { url } = await shipper(context, "InTransit", () => latest);
  await page.goto(url);
  const truck = page.locator(".map-truck");
  await expect(page.getByText("пока не передаёт местоположение")).toBeVisible();
  await expect(truck).toHaveCount(0);

  latest = { position: point(10), isStale: false, staleAfterSeconds: 60 };
  await page.clock.runFor(5_000);
  await expect(page.getByText("На связи", { exact: true })).toBeVisible();
  await expect(page.getByText("72 км/ч")).toBeVisible();
  await expect(truck).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);

  latest = { position: point(10, { accuracyMeters: 1500 }), isStale: true, staleAfterSeconds: 60 };
  await page.clock.runFor(5_000);
  await expect(page.getByText("Давно не на связи")).toBeVisible();
  await expect(page.getByText("точность 1,5 км")).toBeVisible();

  latest = 503;
  await page.clock.runFor(5_000);
  await expect(page.getByText("Связь прервалась")).toBeVisible();
  await expect(truck).toHaveCount(0);
  latest = { position: point(20), isStale: false, staleAfterSeconds: 60 };
  await page.clock.runFor(5_000);
  await expect(truck).toBeVisible();
  latest = 404;
  await page.clock.runFor(5_000);
  await expect(page.getByText("сейчас недоступно")).toBeVisible();
  await expect(truck).toHaveCount(0);
});

test("a shipper waits for the start of the trip, and a closed order has no map", async ({ page, context }) => {
  const waiting = await shipper(context, "Confirmed", () => 404);
  await page.goto(waiting.url);
  await expect(page.getByText("когда перевозчик начнёт рейс")).toBeVisible();
  await context.unrouteAll();
  const closed = await shipper(context, "Closed", () => 404);
  await page.goto(closed.url);
  await expect(page.getByText("Завершён")).toBeVisible();
  await expect(page.getByText("Где машина")).toHaveCount(0);
  expect(closed.polls()).toBe(0);
});
