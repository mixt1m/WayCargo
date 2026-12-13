import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import { delay, detour, foundCount, matchStops, type CargoCard, type Job, type Recommendation, type RecommendationDetail } from "../src/features/matching/matching-model";
import { backend, problem } from "./backend";
import { departure, id, latestEnd, places, planned, uuid } from "./trip-data";

const jobId = uuid("b1");
const job = (change: Partial<Job> = {}): Job => ({ id: jobId, tripId: id, version: "1", state: "Completed", reason: null, processed: 5, rejected: { NoRoute: 2, ProvenInfeasible: 1 }, ...change });
const offer: Recommendation = {
  id: uuid("f1"), cargoId: uuid("c1"), validUntil: "2027-02-28T12:00:00Z", revenue: { amount: "48000.00", currency: "RUB" },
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
  ...item, cargoVersion: "2", route: { type: "MultiLineString", coordinates: [[[37.6, 55.8], [40.4, 56.1]], [[40.4, 56.1], [50.2, 53.2]]] },
  stops: [own[0], { kind: "Pickup", arrival: "2027-03-01T10:30:00Z", departure: "2027-03-01T11:00:00Z", window, zone: "Europe/Moscow" }, own[1],
    { kind: "Delivery", arrival: "2027-03-02T04:00:00Z", departure: "2027-03-02T04:30:00Z", window: { start: "2027-03-02T04:00:00Z", end: "2027-03-02T09:00:00Z" }, zone: "Europe/Samara" }, own[2]],
});
const cargo: CargoCard = {
  id: offer.cargoId, version: "2", title: "Оборудование в ящиках", description: null, price: offer.revenue, expiresAt: "2027-03-01T10:00:00Z",
  pieceCount: 4, totalMassKg: "800.000", totalVolumeM3: "3.200", groups: [],
  pickup: { approximateLocation: places.Moscow.location, locality: "Ногинск", serviceSeconds: "1800", timeZoneId: "Europe/Moscow", window },
  delivery: { approximateLocation: places.Samara.location, locality: "Тольятти", serviceSeconds: "1800", timeZoneId: "Europe/Samara", window },
};
const publishedDetailsPath = (id: string) => `GET /cargo/${id}/published-details`;
const publishedDetails = {
  cargo,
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
  expect(foundCount(job())).toBe(2);
  expect([detour("12400"), detour("-20"), delay("5100"), delay("0")]).toEqual(["крюк 12 км", "без крюка", "дольше на 1 ч 25 мин", "без задержки"]);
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
        return route.fulfill({ json: { items: state.processed === 5 ? [offer, second] : state.processed ? [offer] : [], nextCursor: null } });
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
  await page.goto("/carrier/matching");
  await expect(page.getByLabel("Рейс", { exact: true }).getByRole("option")).toHaveCount(2);
  await page.getByRole("button", { name: "Найти грузы" }).click();
  await expect(page.getByText("Нет допуска")).toBeVisible();
  await page.getByRole("button", { name: "Найти грузы" }).click();
  await expect(page.getByText("Проверено грузов: 2, подошло: 1")).toBeVisible();
  await expect(page.getByRole("button", { name: "Искать заново" })).toBeDisabled();
  await expect(page.getByRole("button", { name: /Оборудование в ящиках/ })).toBeVisible();
  await expect(page.getByText("Закончилось время на один проход")).toBeVisible();
  await page.getByRole("button", { name: "Продолжить" }).click();
  await expect(page.getByText("Проверено грузов: 5, подошло: 2")).toBeVisible();
  expect(versions).toEqual(['"9"', '"10"']);
  expect(keys[0]).toBe(keys[1]);
  expect(page.url()).toContain(`trip=${id}&job=${jobId}`);

  await expect(page.getByText("44 499,50 ₽")).toHaveCount(2);
  await expect(page.locator("path.map-line.proposal")).toHaveCount(2);
  await expect(page.getByText(publishedDetails.pickup.displayAddress)).toBeVisible();
  await expect(page.getByText(publishedDetails.delivery.displayAddress)).toBeVisible();
  await expect(page.getByText(publishedDetails.shipperDisplayName)).toBeVisible();
  await expect(page.getByText("4,8 из 5 · отзывов: 12")).toBeVisible();
  for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [1280, 800]]) {
    await page.setViewportSize({ width, height });
    await expect(page.getByRole("button", { name: "Смотреть отзывы" })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(width);
  }
  await expect(page.locator('a[href^="tel:"], a[href^="mailto:"]')).toHaveCount(0);
  await expect(page.getByRole("listitem").filter({ hasText: "Погрузка нового груза" })).toContainText("Ногинск");
  await page.reload();
  const other = page.getByRole("button", { name: /Груз больше не опубликован/ });
  await other.click();
  await expect(other).toHaveAttribute("aria-pressed", "true");
  await expect(page.getByText("Не учтено: топливо, платные дороги")).toBeVisible();
  await expect(page.getByText("Подробности груза недоступны", { exact: true })).toBeVisible();
  await expect(page.getByText(publishedDetails.shipperDisplayName)).toHaveCount(0);
  await page.getByText("Почему не подошли").click();
  await expect(page.getByText("Не успеть или слишком большой крюк: 2")).toBeVisible();

  await page.getByLabel("Рейс", { exact: true }).selectOption(uuid("e2"));
  await expect(page.getByRole("button", { name: "Найти грузы" })).toBeVisible();
  expect(page.url()).not.toContain("job=");
});

test("a carrier applies for one of the offers", async ({ page, context }) => {
  const bodies: unknown[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === "POST /transport-applications") {
        bodies.push(route.request().postDataJSON());
        return bodies.length === 1 ? problem(route, 409, "StaleVersion") : route.fulfill({ status: 201, json: {}, headers: { ETag: '"1"' } });
      }
      return call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: job(), headers: { ETag: '"1"' } })
        : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer, second], nextCursor: null } })
        : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : problem(route, 404, "NotFound");
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const apply = async () => {
    await page.getByRole("button", { name: "Откликнуться" }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Отправить" }).click();
  };
  await apply();
  await expect(page.getByText("Расчёт устарел")).toBeVisible();
  await apply();
  await expect(page.getByText("Отклик отправлен")).toBeVisible();
  expect(bodies).toEqual([{ recommendationId: offer.id }, { recommendationId: offer.id }]);
  await page.getByRole("button", { name: /Груз больше не опубликован/ }).click();
  await expect(page.getByText("уже отправлен отклик на другой груз")).toBeVisible();
  await expect(page.getByRole("button", { name: "Откликнуться" })).toHaveCount(0);
});

test("an empty list explains itself", async ({ page, context }) => {
  let state = job();
  await backend(context, {
    handle: (route, call) => call === `GET /matching-jobs/${jobId}` ? route.fulfill({ json: state, headers: { ETag: '"1"' } })
      : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [], nextCursor: null } })
      : route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }),
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await expect(page.getByText("Результаты устарели")).toBeVisible();
  state = job({ state: "Partial", reason: "ProviderUnavailable", processed: 0, rejected: {} });
  await page.reload();
  await expect(page.getByText("Пока ничего не нашлось")).toBeVisible();
  state = job({ processed: 3 });
  await page.reload();
  await expect(page.getByText("Подходящих грузов нет")).toBeVisible();
});

test("open recommendation details hide exact addresses after a cargo revision or expiry", async ({ page, context }) => {
  let version = "2";
  let expired = false;
  const recommendationPath = `GET /matching-jobs/${jobId}/recommendations/${offer.id}`;
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /matching-jobs/${jobId}`) return route.fulfill({ json: job(), headers: { ETag: '"1"' } });
      if (call === `GET /matching-jobs/${jobId}/recommendations`) return route.fulfill({ json: { items: [offer], nextCursor: null } });
      if (call === recommendationPath && expired) return problem(route, 404, "NotFound");
      if (call === publishedDetailsPath(offer.cargoId)) return route.fulfill({ json: { ...publishedDetails, cargo: { ...cargo, version } } });
      return route.fulfill({ json: basics[call] ?? {}, headers: { ETag: '"2"' } });
    },
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  const address = page.getByText(publishedDetails.pickup.displayAddress);
  await expect(address).toBeVisible();
  version = "3";
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await expect(page.getByText("Груз изменился", { exact: true })).toBeVisible();
  await expect(address).toHaveCount(0);
  expired = true;
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
  await expect(page.getByText("Рекомендация недоступна", { exact: true })).toBeVisible();
  await expect(address).toHaveCount(0);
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
        : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer], nextCursor: null } })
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
      : call === `GET /matching-jobs/${jobId}/recommendations` ? route.fulfill({ json: { items: [offer, second], nextCursor: "next" } })
      : basics[call] ? route.fulfill({ json: basics[call], headers: { ETag: '"2"' } }) : problem(route, 404, "NotFound"),
  });
  await page.goto(`/carrier/matching?trip=${id}&job=${jobId}`);
  await expect(page.getByText("Подложка карты недоступна")).toBeVisible();
  await page.getByText("Почему не подошли").click();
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
