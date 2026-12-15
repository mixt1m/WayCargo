import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { delay, detour, matchStops, routeLines, type CargoCard, type Job, type Recommendation, type RecommendationDetail } from "../src/features/matching/matching-model";
import { backend, problem } from "./backend";
import { departure, id, latestEnd, places, planned, uuid, vehicle } from "./trip-data";

const jobId = uuid("b1");
const job = (change: Partial<Job> = {}): Job => ({ id: jobId, tripId: id, version: "1", state: "Completed", reason: null, processed: 5, rejected: { NoRoute: 2, ProvenInfeasible: 1 }, ...change });
const offer: Recommendation = {
  id: uuid("f1"), cargoId: uuid("c1"), validUntil: new Date(Date.now() + 15 * 60_000).toISOString(), revenue: { amount: "48000.00", currency: "RUB" },
  economics: { knownExtraCosts: { amount: "3500.50", currency: "RUB" }, extraProfit: { amount: "44499.50", currency: "RUB" }, missingCosts: [] },
  additionalMeters: "12400", drivingSeconds: "1500", totalSeconds: "5100", minimumKg: "1200.000", minimumM3: "1.500", warnings: ["TruckLengthAndWidthNotVerified", "TerritoryUnknown", "DomesticRouteUnconfirmed"],
};
const second: Recommendation = { ...offer, id: uuid("f2"), cargoId: uuid("c2"), additionalMeters: "-20", totalSeconds: "0",
  economics: { knownExtraCosts: { amount: "0.00", currency: "RUB" }, extraProfit: null, missingCosts: ["Fuel", "Toll"] } };
const trip = planned();
const own = trip.plan!.stops.map(({ stop, arrival, departure: leave }) =>
  ({ kind: stop.kind, arrival, departure: leave, window: stop.visit.window, zone: stop.visit.place.timeZoneId }));
const window = { start: "2027-03-01T10:00:00Z", end: "2027-03-01T15:00:00Z" };
const detail = (item: Recommendation): RecommendationDetail => ({
  ...item, cargoVersion: "2", tripVersion: trip.version, source: "Automatic",
  baselineRoute: { type: "MultiLineString", coordinates: [[[37.6, 55.8], [40.4, 56.1]], [[40.4, 56.1], [50.2, 53.2]]] },
  route: { type: "MultiLineString", coordinates: [[[37.6, 55.8], [40.4, 56.1]], [[40.4, 56.1], [46.789012, 53.234567], [50.2, 53.2]]] },
  baselineStops: trip.plan!.stops.map(({ stop }) => stop.visit.place.location),
  cargoStops: [{ kind: "Pickup", location: { latitude: 52.678901, longitude: 38.234567 } },
    { kind: "Delivery", location: { latitude: 53.234567, longitude: 46.789012 } }],
  stops: [own[0], { kind: "Pickup", arrival: "2027-03-01T10:30:00Z", departure: "2027-03-01T11:00:00Z", window, zone: "Europe/Moscow" }, own[1],
    { kind: "Delivery", arrival: "2027-03-02T04:00:00Z", departure: "2027-03-02T04:30:00Z", window: { start: "2027-03-02T04:00:00Z", end: "2027-03-02T09:00:00Z" }, zone: "Europe/Samara" }, own[2]],
});
const basisTime = { drivingSeconds: "7000", waitingSeconds: "3000", serviceSeconds: "0", otherSeconds: "0", totalSeconds: "10000" };
const detailedOffer: RecommendationDetail = {
  ...detail(offer), additionalMeters: "-12000", drivingSeconds: "-1200", totalSeconds: "-1800",
  time: {
    baseline: basisTime,
    proposed: { drivingSeconds: "5800", waitingSeconds: "600", serviceSeconds: "1800", otherSeconds: "0", totalSeconds: "8200" },
    change: { drivingSeconds: "-1200", waitingSeconds: "-2400", serviceSeconds: "1800", otherSeconds: "0", totalSeconds: "-1800" },
  },
  economics: {
    knownExtraCosts: { amount: "-700.00", currency: "RUB" }, extraProfit: null, missingCosts: ["Toll"],
    afterKnownCosts: { amount: "48700.00", currency: "RUB" },
    details: { knownTotal: { amount: "-700.00", currency: "RUB" },
      fuel: "-500", operating: "-100", driving: "-150", serviceWait: "50", toll: null, missingCosts: ["Toll"] },
  },
};
const cargo: CargoCard = {
  id: offer.cargoId, version: "2", title: "Оборудование в ящиках", description: null, price: offer.revenue, expiresAt: "2027-03-01T10:00:00Z",
  pieceCount: 4, totalMassKg: "800.000", totalVolumeM3: "3.200", groups: [],
  pickup: { approximateLocation: places.Moscow.location, locality: "Ногинск", serviceSeconds: "1800", timeZoneId: "Europe/Moscow", window },
  delivery: { approximateLocation: places.Samara.location, locality: "Тольятти", serviceSeconds: "1800", timeZoneId: "Europe/Samara", window },
};
const publishedDetailsPath = (id: string) => `GET /cargo/${id}/published-details`;
const publishedDetails = {
  cargo: { ...cargo, groups: [{
    quantity: 4, shape: "Box", size: { lengthMm: 1200, widthMm: 800, heightMm: 1000 }, massKg: "200",
    volumeM3: "0.96", allowedOrientations: ["XYZ", "YXZ"] as const, stackable: true, maxTopMassKg: "300",
    requiredTemperature: { minCelsius: "2", maxCelsius: "8" }, tags: ["Сухое хранение"], constraintsKnown: true,
  }] },
  pickup: { ...places.Moscow, displayAddress: "Ногинск, Синтетический проезд, 42" },
  delivery: { ...places.Samara, displayAddress: "Тольятти, Синтетическая улица, 18" },
  shipperDisplayName: "Синтетический отправитель",
  shipperReputation: { count: "12", average: "4.8" },
};
const item = { id, vehicleId: trip.vehicleId!, version: "2", state: "Planned", departure, latestEnd, origin: places.Moscow.displayAddress, destination: places.Samara.displayAddress };
const basics: Record<string, unknown> = {
  "GET /trips/mine": { items: [{ ...item, id: uuid("e0"), state: "Draft" }, item, { ...item, id: uuid("e2"), departure: "2027-04-01T06:00:00Z" }], nextCursor: null },
  [`GET /trips/${id}`]: trip, [`GET /cargo/${offer.cargoId}`]: cargo, "GET /cargo/published": { items: [cargo], nextCursor: null },
  [publishedDetailsPath(offer.cargoId)]: publishedDetails,
  [`GET /matching-jobs/${jobId}/recommendations/${offer.id}`]: detail(offer), [`GET /matching-jobs/${jobId}/recommendations/${second.id}`]: detail(second),
};

test("new stops are told apart from the planned ones", () => {
  expect(matchStops(detail(offer).stops, trip.plan).map(({ estimate, planned: stop }) => [estimate.kind, stop?.visit.place.displayAddress])).toEqual([
    ["Start", places.Moscow.displayAddress], ["Pickup", undefined], ["Break", places.Vladimir.displayAddress], ["Delivery", undefined], ["End", places.Samara.displayAddress]]);
  expect([detour("12400"), detour("-2000"), delay("5100"), delay("-120"), delay("0")])
    .toEqual(["крюк 12 км", "короче на 2 км", "дольше на 1 ч 25 мин", "раньше на 2 мин", "без задержки"]);
});

test("a proposed finish appears on the map and timeline and requires consent", async ({ page, context }) => {
  const bodies: unknown[] = [];
  const updated = detailedOffer;
  const proposed = { ...places.Samara, location: updated.cargoStops[1].location, displayAddress: "Пестрецы, тестовая выгрузка" };
  await backend(context, { handle: (route, call) => {
    if (call === "POST /transport-applications") {
      bodies.push(route.request().postDataJSON());
      return route.fulfill({ status: 201, json: {}, headers: { ETag: '"1"' } });
    }
    if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: job({ state: "Partial", reason: "VariantBudget" }) });
    if (call === `GET /matching-jobs/${jobId}/recommendations`) {
      return route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } });
    }
    if (call === `GET /matching-jobs/${jobId}/recommendations/${offer.id}`) {
      return route.fulfill({ json: { ...updated, finishChange: { previous: places.Samara, proposed }, searchIncomplete: true } });
    }
    return basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : problem(route, 404, "NotFound");
  } });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await expect(page.getByText("Частичный результат")).toBeVisible();
  await expect(page.getByRole("button", { name: "Продолжить", exact: true })).toHaveCount(0);
  await expect(page.getByRole("region", { name: "Карта сравнения маршрутов" }).locator('[title="Предлагаемый финиш"]')).toBeVisible();
  await expect(page.locator(".timeline li").last()).toContainText(proposed.displayAddress);
  await expect(page.getByText("короче на 12 км", { exact: true })).toBeVisible();
  await expect(page.getByText("−30 мин", { exact: true })).toBeVisible();
  await expect(page.getByText("−40 мин", { exact: true })).toBeVisible();
  await expect(page.getByText("+30 мин", { exact: true })).toBeVisible();
  await expect(page.getByText("Сумма после известных расходов")).toBeVisible();
  await expect(page.getByText("Расчётная прибыль")).toHaveCount(0);
  await page.getByText("Статьи расходов", { exact: true }).click();
  await expect(page.getByText("−500,00 ₽")).toBeVisible();
  await expect(page.getByText("Платные дороги", { exact: true }).locator("..")).toContainText("Нет данных");
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    await expect(page.getByText("Предлагаемый финиш", { exact: true }).first()).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
  await page.getByRole("button", { name: "Откликнуться" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog).toContainText(proposed.displayAddress);
  await expect(dialog).toContainText(places.Samara.displayAddress);
  expect(bodies).toEqual([]);
  await dialog.getByRole("button", { name: "Согласиться и отправить" }).click();
  await expect(page.getByText(/Отклик отправлен/)).toBeVisible();
  expect(bodies).toEqual([{ recommendationId: offer.id, acceptFinishChange: true }]);
});

test("a search runs, pauses, continues and survives a reload", async ({ page, context }) => {
  let state = job({ state: "Queued", processed: 0, rejected: {} });
  const keys: string[] = [];
  const versions: string[] = [];
  let polls = 0;
  let refuseStart = true;
  await backend(context, {
    handle: (route, call) => {
      if (call === `POST /trips/${id}/matching-jobs`) {
        keys.push(route.request().headers()["idempotency-key"]);
        if (refuseStart) {
          refuseStart = false;
          return problem(route, 403, "Forbidden");
        }
        return route.fulfill({ status: 202, json: state, headers: { ETag: '"1"' } });
      }
      if (call === `GET /matching-jobs/${jobId}`) {
        polls++;
        if (polls === 2) state = job({ state: "Running", version: "4", processed: 2, rejected: { NoRoute: 1 } });
        if (polls === 3) state = job({ state: "Partial", version: "9", reason: "Deadline", processed: 3, rejected: { NoRoute: 2 } });
        return route.fulfill({ json: state, headers: { ETag: `"${state.version}"` } });
      }
      if (call === `GET /matching-jobs/${jobId}/recommendations`) {
        return route.fulfill({ json: { items: state.processed === 5 ? [offer, second] : state.processed ? [offer] : [], nextCursor: null, totalCount: state.processed === 5 ? 2 : state.processed ? 1 : 0 } });
      }
      if (call === `POST /matching-jobs/${jobId}/continue`) {
        versions.push(route.request().headers()["if-match"]);
        if (versions.length === 1) {
          state = { ...state, version: "10" };
          return problem(route, 412, "PreconditionFailed");
        }
        state = job({ version: "12" });
        return route.fulfill({ status: 202, json: state, headers: { ETag: '"12"' } });
      }
      return basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : problem(route, 404, "NotFound");
    },
  });
  await page.goto("/carrier/matching?tab=trip");
  await expect(page.getByLabel("Рейс", { exact: true }).getByRole("option")).toHaveCount(2);
  await page.getByRole("button", { name: "Найти грузы" }).click();
  await expect(page.getByText("Нет допуска")).toBeVisible();
  await page.getByRole("button", { name: "Найти грузы" }).click();
  await expect(page.getByText("Подходящих грузов пока: 1")).toBeVisible();
  await expect(page.getByRole("button", { name: "Искать заново" })).toBeDisabled();
  await expect(page.getByRole("button", { name: /Оборудование в ящиках/ })).toBeVisible();
  await expect(page.getByText("Закончилось время на один проход")).toBeVisible();
  await page.getByRole("button", { name: "Продолжить" }).click();
  await expect(page.getByText("Подходящих грузов: 2")).toBeVisible();
  expect(versions).toEqual(['"9"', '"10"']);
  expect(keys[0]).toBe(keys[1]);
  expect(page.url()).toContain(`trip=${id}&job=${jobId}`);

  await expect(page.getByText("44 499,50 ₽")).toHaveCount(2);
  const map = page.getByRole("region", { name: "Карта сравнения маршрутов" });
  await expect(map.locator("path.map-line:not(.proposal)")).toHaveCount(2);
  await expect(map.getByRole("link", { name: "Geoapify" })).toHaveAttribute("href", "https://www.geoapify.com/");
  await expect(map.getByRole("link", { name: "OpenStreetMap contributors" })).toBeVisible();
  await expect(map.locator("path.map-line.proposal")).toHaveCount(2);
  await expect(map.locator(".map-stop:not(.cargo-stop)")).toHaveCount(3);
  await expect(map.locator(".cargo-stop")).toHaveText(["П", "В"]);
  await expect(page.getByRole("list", { name: "Обозначения на карте" })).toContainText("Предварительный маршрут");
  await expect(page.getByText(publishedDetails.pickup.displayAddress)).toBeVisible();
  await expect(page.getByText(publishedDetails.delivery.displayAddress)).toBeVisible();
  await expect(page.getByText(publishedDetails.shipperDisplayName)).toBeVisible();
  await expect(page.getByText("4,8 из 5 · отзывов: 12")).toBeVisible();
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    await expect(page.getByRole("button", { name: "Смотреть отзывы" })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    await expect.poll(() => map.evaluate(element => {
      const bounds = element.getBoundingClientRect();
      return [...element.querySelectorAll(".map-stop, path.map-line")].every(layer => {
        const box = layer.getBoundingClientRect();
        return box.left >= bounds.left && box.top >= bounds.top && box.right <= bounds.right && box.bottom <= bounds.bottom;
      });
    })).toBe(true);
  }
  await expect(page.locator('a[href^="tel:"], a[href^="mailto:"]')).toHaveCount(0);
  await expect(page.getByRole("listitem").filter({ hasText: "Погрузка нового груза" })).toContainText("Ногинск");
  await page.reload();
  const other = page.getByRole("button", { name: /Груз больше не опубликован/ });
  await other.click();
  await expect(other).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByText("Рекомендация недоступна", { exact: true })).toBeVisible();
  await expect(map).toHaveCount(0);
  await expect(page.getByText(publishedDetails.shipperDisplayName)).toHaveCount(0);
  await expect(page.getByText("Почему не подошли")).toHaveCount(0);
  await expect(page.getByText(/Проверено грузов/)).toHaveCount(0);

  await page.getByLabel("Рейс", { exact: true }).selectOption(uuid("e2"));
  await expect(page.getByRole("button", { name: "Найти грузы" })).toBeVisible();
  expect(page.url()).not.toContain("job=");
});

test("a terminal partial search keeps its offer and explains the exhausted candidate", async ({ page, context }) => {
  const state = job({ state: "Partial", reason: "CandidateDeadline", processed: 2, rejected: {} });
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: state });
      if (call === `GET /matching-jobs/${jobId}/recommendations`) {
        return route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } });
      }
      return basics[call] ? route.fulfill({ json: basics[call] }) : problem(route, 404, "NotFound");
    },
  });
  await page.goto(`/carrier/matching?tab=trip&trip=${id}&job=${jobId}`);
  await expect(page.getByText("Часть грузов осталась без оценки")).toBeVisible();
  await expect(page.getByRole("button", { name: "Продолжить" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: /Оборудование в ящиках/ })).toBeVisible();
});

test("a carrier applies for one of the offers", async ({ page, context }) => {
  const bodies: unknown[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === "POST /transport-applications") {
        bodies.push(route.request().postDataJSON());
        return route.fulfill({ status: 201, json: {}, headers: { ETag: '"1"' } });
      }
      return call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: job(), headers: { ETag: '"1"' } })
        : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer, second], nextCursor: null, totalCount: 2 } })
        : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : problem(route, 404, "NotFound");
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const apply = async () => {
    await page.getByRole("button", { name: "Откликнуться" }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Отправить" }).click();
  };
  await apply();
  await expect(page.getByText("Отклик отправлен")).toBeVisible();
  expect(bodies).toEqual([{ recommendationId: offer.id }]);
  await page.getByRole("button", { name: /Груз больше не опубликован/ }).click();
  await expect(page.getByText("Рекомендация недоступна")).toBeVisible();
  await expect(page.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
});

test("an empty list explains itself", async ({ page, context }) => {
  let state = job({ state: "Failed", reason: "StaleVersion" });
  await backend(context, {
    handle: (route, call) => call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: state, headers: { ETag: '"1"' } })
      : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [], nextCursor: null, totalCount: 0 } })
      : route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }),
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await expect(page.getByText("Результаты устарели")).toBeVisible();
  state = job({ state: "Partial", reason: "ProviderUnavailable", processed: 0, rejected: {} });
  await page.reload();
  await expect(page.getByText("Пока ничего не нашлось")).toBeVisible();
  await expect(page.getByText("Подходящих грузов пока: 0")).toBeVisible();
  await expect(page.getByText("Сервис маршрутов недоступен")).toBeVisible();
  await expect(page.getByRole("button", { name: "Продолжить" })).toBeVisible();
  state = job({ processed: 3 });
  await page.reload();
  await expect(page.getByText("Подходящих грузов нет")).toBeVisible();
});

test("the current recommendation count does not depend on the cursor", async ({ page, context }) => {
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: job(), headers: { ETag: '"1"' } });
      if (call === `GET /matching-jobs/${jobId}/recommendations`) {
        const next = new URL(route.request().url()).searchParams.has("cursor");
        return route.fulfill({ json: { items: [next ? second : offer], nextCursor: next ? null : "next", totalCount: 2 } });
      }
      return route.fulfill({ json: basics[call] ?? {} });
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const offers = page.getByRole("list", { name: "Подходящие грузы" });
  await expect(offers.getByRole("listitem")).toHaveCount(1);
  await expect(page.getByText("Подходящих грузов: 2")).toBeVisible();
  await page.getByRole("button", { name: "Далее" }).click();
  await expect(offers.getByText("Груз больше не опубликован")).toBeVisible();
  await expect(page.getByText("Подходящих грузов: 2")).toBeVisible();
  await page.getByRole("button", { name: "Назад" }).click();
  await expect(offers.getByText("Оборудование в ящиках")).toBeVisible();
});

test("a running search can be cancelled", async ({ page, context }) => {
  let state = job({ state: "Running", processed: 0, rejected: {} });
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: state, headers: { ETag: '"1"' } });
      if (call === `POST /matching-jobs/${jobId}/cancel`) {
        state = job({ state: "Cancelled", processed: 0, rejected: {}, version: "2" });
        return route.fulfill({ json: state, headers: { ETag: '"2"' } });
      }
      if (call === `GET /matching-jobs/${jobId}/recommendations`) {
        return route.fulfill({ json: { items: [], nextCursor: null, totalCount: 0 } });
      }
      return route.fulfill({ json: basics[call] ?? {} });
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await page.getByRole("button", { name: "Остановить" }).click();
  await expect(page.getByText("Поиск остановлен")).toBeVisible();
  await expect(page.getByRole("button", { name: "Продолжить" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Искать заново" })).toBeEnabled();
});

test("open recommendation details hide the map, addresses and apply dialog after a cargo revision", async ({ page, context }) => {
  let version = "2";
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: job(), headers: { ETag: '"1"' } });
      if (call === `GET /matching-jobs/${jobId}/recommendations`) return route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } });
      if (call === publishedDetailsPath(offer.cargoId)) return route.fulfill({ json: { ...publishedDetails, cargo: { ...cargo, version } } });
      return route.fulfill({ json: basics[call] ?? {}, headers: { ETag: '"2"' } });
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const address = page.getByText(publishedDetails.pickup.displayAddress);
  await expect(address).toBeVisible();
  const map = page.getByRole("region", { name: "Карта сравнения маршрутов" });
  await expect(map).toBeVisible();
  await page.getByRole("button", { name: "Откликнуться" }).click();
  version = "3";
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await expect(page.getByText("Рекомендация недоступна", { exact: true })).toBeVisible();
  await expect(address).toHaveCount(0);
  await expect(map).toHaveCount(0);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
});

test("a legacy comparison keeps the current offer and never substitutes the trip route", async ({ page, context }) => {
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: job(), headers: { ETag: '"1"' } });
      if (call === `GET /matching-jobs/${jobId}/recommendations`) return route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } });
      if (call === `GET /matching-jobs/${jobId}/recommendations/${offer.id}`) return route.fulfill({
        json: { ...detail(offer), route: null, baselineRoute: null, baselineStops: [], cargoStops: [] },
      });
      return route.fulfill({ json: basics[call] ?? {}, headers: { ETag: '"2"' } });
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await expect(page.getByText("Для этого расчёта сравнение на карте недоступно")).toBeVisible();
  await expect(page.getByRole("region", { name: "Карта сравнения маршрутов" })).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Расписание с грузом" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Откликнуться" })).toBeEnabled();
});

test("the open card hides exact details when its recommendation expires", async ({ page, context }) => {
  await page.clock.install();
  await backend(context, {
    handle: (route, call) => call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: job(), headers: { ETag: '"1"' } })
      : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } })
      : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : undefined,
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const map = page.getByRole("region", { name: "Карта сравнения маршрутов" });
  await expect(map).toBeVisible();
  await page.clock.fastForward(15 * 60_000);
  await expect(page.getByText("Рекомендация недоступна", { exact: true })).toBeVisible();
  await expect(map).toHaveCount(0);
  await expect(page.getByText(publishedDetails.pickup.displayAddress)).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
});

test("a newer trip read hides the comparison while the job status is still current", async ({ page, context }) => {
  let version = trip.version;
  await backend(context, {
    handle: (route, call) => call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: job(), headers: { ETag: '"1"' } })
      : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } })
      : call === `GET /trips/${id}` ? route.fulfill({ json: { ...trip, version } })
      : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : undefined,
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const map = page.getByRole("region", { name: "Карта сравнения маршрутов" });
  await expect(map).toBeVisible();
  version = "3";
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await expect(page.getByText("Рекомендация недоступна", { exact: true })).toBeVisible();
  await expect(map).toHaveCount(0);
  await expect(page.getByText(publishedDetails.pickup.displayAddress)).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
});

for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
  test(`manual selection calculates one pair and submits a regular application at ${width}×${height}`, async ({ page, context }) => {
    await page.setViewportSize({ width, height });
    const activeId = uuid("e2");
    const chosen = width < 1400 ? activeId : id;
    const calculate = `POST /trips/${chosen}/manual-recommendations/${cargo.id}`;
    const resultPath = `GET /manual-recommendations/${offer.id}`;
    let respond!: () => void;
    const firstCalculation = new Promise<void>(resolve => { respond = resolve; });
    let stale = false;
    const keys: string[] = [];
    const submissions: unknown[] = [];
    const { calls } = await backend(context, {
      handle: async (route, call) => {
        if (call === calculate) {
          keys.push(route.request().headers()["idempotency-key"]);
          if (keys.length === 1) {
            await firstCalculation;
            return problem(route, 409, "NotFoundWithinBudget");
          }
          return route.fulfill({ json: { id: offer.id } });
        }
        if (call === resultPath) return stale ? problem(route, 409, "StaleVersion")
          : route.fulfill({ json: { ...detailedOffer, source: "Manual" } });
        if (call === "GET /trips/mine") return route.fulfill({ json: { items: [
          { ...item, id: uuid("e0"), state: "Draft" }, item, { ...item, id: activeId, state: "Active" },
        ], nextCursor: null } });
        if (call === "GET /vehicles/mine") return route.fulfill({ json: { items: [vehicle], nextCursor: null } });
        if (call === `GET /trips/${activeId}`) return route.fulfill({ json: { ...trip, id: activeId, state: "Active" } });
        if (call === "POST /transport-applications") {
          submissions.push(route.request().postDataJSON());
          return route.fulfill({ status: 201, json: {} });
        }
        return route.fulfill({ json: basics[call] ?? {} });
      },
    });
    await page.goto("/carrier/matching");
    await page.getByRole("tab", { name: "Все грузы" }).click();
    await page.getByRole("button", { name: /Подробнее о грузе/ }).click();
    const dialog = page.getByRole("dialog", { name: "Подробности груза" });
    await dialog.getByRole("button", { name: "Подобрать к существующему рейсу" }).click();
    const select = dialog.getByLabel("Рейс", { exact: true });
    await expect(select.getByRole("option")).toHaveCount(3);
    await select.selectOption(chosen);
    await expect(dialog.getByText(/^Автомобиль:/)).toContainText("кг");
    const check = dialog.getByRole("button", { name: "Проверить перевозку" });
    await check.focus();
    await page.keyboard.press("Enter");
    await expect(dialog.getByRole("status")).toContainText("Проверяем возможность перевозки");
    await expect(select).toBeDisabled();
    respond();
    await expect(dialog.getByRole("alert")).toContainText("подходящий план не найден");
    await expect(dialog.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
    await check.click();
    const map = dialog.getByRole("region", { name: "Карта сравнения маршрутов" });
    await expect(map.locator(".cargo-stop")).toHaveText(["П", "В"]);
    await expect(dialog.getByText(publishedDetails.pickup.displayAddress)).toBeVisible();
    await expect(dialog.getByText(publishedDetails.shipperDisplayName)).toBeVisible();
    await expect(dialog.getByText("Характеристики грузовых мест")).toBeVisible();
    await expect(dialog.getByText(/4 шт. · 1200 × 800 × 1000 мм · 200 кг за место/)).toBeVisible();
    await expect(dialog.getByText(/Не кантовать\. Можно поворачивать горизонтально.*300 кг.*2 до 8 °C.*Сухое хранение/)).toBeVisible();
    await expect(dialog.getByRole("heading", { name: "Расписание с грузом" })).toBeVisible();
    await expect(dialog.getByRole("heading", { name: "Деньги и место" })).toBeVisible();
    await expect(dialog.getByText("−20 мин", { exact: true })).toBeVisible();
    await dialog.getByText("Статьи расходов", { exact: true }).click();
    await expect(dialog.getByText("−500,00 ₽")).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
    expect(await dialog.evaluate(element => element.scrollWidth)).toBe(await dialog.evaluate(element => element.clientWidth));
    expect(keys[0]).toBeTruthy();
    expect(keys[0]).toBe(keys[1]);
    expect(calls.filter(call => call.startsWith("POST /trips/"))).toEqual([calculate, calculate]);

    await dialog.getByRole("button", { name: "Откликнуться" }).click();
    await page.getByRole("dialog", { name: "Отправить отклик?" }).getByRole("button", { name: "Отправить" }).click();
    await expect(dialog.getByText("Отклик отправлен")).toBeVisible();
    expect(submissions).toEqual([{ recommendationId: offer.id }]);
    stale = true;
    await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    await expect(dialog.getByText("Рекомендация недоступна")).toBeVisible();
    await expect(map).toHaveCount(0);
    await expect(dialog.getByText(publishedDetails.pickup.displayAddress)).toHaveCount(0);
    await expect(dialog.getByText(publishedDetails.shipperDisplayName)).toHaveCount(0);
    await expect(dialog.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
  });
}

test("manual selection offers trip creation when no eligible trip state is listed", async ({ page, context }) => {
  await backend(context, {
    handle: (route, call) => route.fulfill({
      json: call === "GET /trips/mine" ? { items: [{ ...item, state: "Draft" }], nextCursor: null } : basics[call] ?? {},
    }),
  });
  await page.goto("/carrier/matching");
  await page.getByRole("tab", { name: "Все грузы" }).click();
  await page.getByRole("button", { name: /Подробнее о грузе/ }).click();
  const dialog = page.getByRole("dialog", { name: "Подробности груза" });
  await dialog.getByRole("button", { name: "Подобрать к существующему рейсу" }).click();
  await expect(dialog.getByText("Нет рейсов для подбора")).toBeVisible();
  await expect(dialog.getByRole("link", { name: "Создать рейс" })).toHaveAttribute("href", "/carrier/trips/new");
});

test("the trip map displays the saved route after confirmation", async ({ page, context }) => {
  const saved = planned();
  let confirmed = false;
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle, eligible: true }, headers: { ETag: '"2"' } });
      if (call !== `GET /trips/${id}`) return undefined;
      const current = confirmed ? { ...saved, version: "3", plan: { ...saved.plan!, version: "2", route: {
        ...saved.plan!.route, lines: routeLines(detail(offer).route!),
      } } } : saved;
      return route.fulfill({ json: current, headers: { ETag: `"${current.version}"` } });
    },
  });
  await page.goto(`/carrier/trips/${id}`);
  const map = page.getByRole("region", { name: "Карта рейса" });
  const lines = map.locator("path.map-line");
  await expect(lines).toHaveCount(2);
  const oldDrawing = await lines.last().getAttribute("d");
  confirmed = true;
  await page.reload();
  await expect(lines).toHaveCount(2);
  await expect(lines.last()).not.toHaveAttribute("d", oldDrawing!);
  await expect(map.locator("path.proposal")).toHaveCount(0);
});

for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
  test(`published cargo details open from the catalog at ${width}×${height}`, async ({ page, context }) => {
    await page.setViewportSize({ width, height });
    let respond!: () => void;
    const loading = new Promise<void>(resolve => { respond = resolve; });
    let available = true;
    let unrated = false;
    const reviewsPath = publishedDetailsPath(offer.cargoId) + "/reviews";
    const { calls } = await backend(context, {
      handle: async (route, call) => {
        if (call === publishedDetailsPath(offer.cargoId)) {
          await loading;
          return available ? route.fulfill({ json: unrated
            ? { ...publishedDetails, shipperReputation: { count: "0", average: null } }
            : publishedDetails }) : problem(route, 404, "NotFound");
        }
        if (call === reviewsPath) {
          if (!available) return problem(route, 404, "NotFound");
          const next = new URL(route.request().url()).searchParams.has("cursor");
          return route.fulfill({ json: {
            ...publishedDetails.shipperReputation,
            items: [{ id: uuid(next ? "f2" : "f1"), rating: 5, comment: next ? "Второй отзыв" : "Первый отзыв", createdAt: window.start }],
            nextCursor: next ? null : "next",
          } });
        }
        return route.fulfill({ json: basics[call] ?? { items: [], nextCursor: null } });
      },
    });
    await page.goto("/carrier/matching");
    await page.getByRole("tab", { name: "Все грузы" }).click();
    const open = page.getByRole("button", { name: /Подробнее о грузе/ });
    await expect(open).toBeVisible();
    expect(calls).not.toContain(publishedDetailsPath(offer.cargoId));
    await open.focus();
    await page.keyboard.press("Enter");
    const dialog = page.getByRole("dialog", { name: "Подробности груза" });
    await expect(dialog.getByRole("status")).toHaveText("Загрузка…");
    respond();
    await expect(dialog.getByText(publishedDetails.pickup.displayAddress)).toBeVisible();
    await expect(dialog.getByText(publishedDetails.delivery.displayAddress)).toBeVisible();
    await expect(dialog.getByText(publishedDetails.shipperDisplayName)).toBeVisible();
    await expect(dialog.locator('a[href^="tel:"], a[href^="mailto:"]')).toHaveCount(0);
    expect(calls).not.toContain(reviewsPath);
    const show = dialog.getByRole("button", { name: "Смотреть отзывы" });
    await show.focus();
    await page.keyboard.press("Enter");
    const reviewsDialog = page.getByRole("dialog", { name: "Отзывы об отправителе" });
    await expect(reviewsDialog.getByText("Первый отзыв")).toBeVisible();
    await reviewsDialog.getByRole("button", { name: "Далее" }).click();
    await expect(reviewsDialog.getByText("Второй отзыв")).toBeVisible();
    await reviewsDialog.getByRole("button", { name: "Назад" }).click();
    await expect(reviewsDialog.getByText("Первый отзыв")).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);

    available = false;
    await reviewsDialog.getByRole("button", { name: "Далее" }).click();
    await expect(reviewsDialog.getByRole("alert")).toContainText("Отзывы не загрузились");
    await expect(reviewsDialog.getByText("Первый отзыв")).toHaveCount(0);
    await page.keyboard.press("Escape");
    await expect(show).toBeFocused();
    await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    await expect(dialog.getByText("Подробности груза недоступны", { exact: true })).toBeVisible();
    await expect(dialog.getByText(publishedDetails.pickup.displayAddress)).toHaveCount(0);
    await page.keyboard.press("Escape");
    await expect(open).toBeFocused();
    available = true;
    unrated = true;
    await open.click();
    await expect(dialog.getByText("Нет отзывов", { exact: true })).toBeVisible();
    await expect(dialog.getByRole("button", { name: "Смотреть отзывы" })).toHaveCount(0);
  });
}

for (const initialState of ["Partial", "Completed", "Cancelled"] as const) {
  test(`an open ${initialState} result drops its offer and pending action when the trip changes`, async ({ page, context }) => {
    let state = job({ state: initialState, reason: initialState === "Partial" ? "Deadline" : null });
    await backend(context, {
      handle: (route, call) => call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: state, headers: { ETag: '"1"' } })
        : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer], nextCursor: null, totalCount: 1 } })
        : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : undefined,
    });
    await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
    await page.getByRole("button", { name: "Откликнуться" }).click();
    await expect(page.getByRole("dialog")).toBeVisible();
    state = job({ state: initialState === "Cancelled" ? "Cancelled" : "Failed", reason: "StaleVersion", version: "2" });
    await expect(page.getByRole("dialog")).toHaveCount(0, { timeout: 10_000 });
    await expect(page.getByText("Результаты устарели")).toBeVisible();
    for (const name of ["Откликнуться", "Продолжить", "Отправить"]) {
      await expect(page.getByRole("button", { name })).toHaveCount(0);
    }
  });
}

async function checkPage(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(results.violations).toEqual([]);
}
test("matching fits 1280 px and passes accessibility checks", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await backend(context, {
    handle: (route, call) => call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: job({ state: "Partial", reason: "Deadline" }), headers: { ETag: '"1"' } })
      : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer, second], nextCursor: "next", totalCount: 3 } })
      : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : problem(route, 404, "NotFound"),
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await expect(page.getByText("Подложка карты недоступна")).toBeVisible();
  await checkPage(page);
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768]]) {
    await page.setViewportSize({ width, height });
    await expect(page.getByText(publishedDetails.pickup.displayAddress)).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.getByRole("tab", { name: "Все грузы" }).click();
  await expect(page.getByRole("rowheader", { name: /Оборудование в ящиках/ })).toBeVisible();
  await checkPage(page);
});
