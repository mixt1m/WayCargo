import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { components } from "../src/api/generated/waycargo-v1";
import { backend, problem } from "./backend";
import { uuid } from "./trip-data";

type ReviewItem = components["schemas"]["ReviewItem"];
const item = (id: string, change: Partial<ReviewItem> = {}): ReviewItem => ({
  id: uuid(id), version: "1", ownerId: uuid("a1"), purpose: "DriverLicense", subjectId: uuid("a1"), format: "Pdf", sizeBytes: 1_240_000,
  createdAt: "2027-02-01T07:00:00Z", ownerName: "Иван Водитель", vehicle: null, ...change,
});
const truck = item("e2", { purpose: "VehicleDocument", subjectId: uuid("d1"), vehicle: { bodyKind: "Box", maxPayloadKg: "5000" } });
const roles = ["Administrator"];
const row = (page: Page, title: string) => page.getByRole("row").filter({ hasText: title });

test("an administrator approves one document and rejects another with a reason", async ({ page, context }) => {
  let queue = [item("e1"), truck];
  const sent: { call: string; match: string; key: string; body: unknown }[] = [];
  await backend(context, {
    roles,
    handle: (route, call) => {
      if (call === "GET /admin/documents") return route.fulfill({ json: { items: queue, nextCursor: null } });
      const headers = route.request().headers();
      sent.push({ call, match: headers["if-match"], key: headers["idempotency-key"], body: route.request().postDataJSON() });
      if (sent.length === 1) return problem(route, 503, "ProviderUnavailable");
      queue = queue.filter(document => !call.includes(document.id));
      return route.fulfill({ json: {} });
    },
  });
  await page.goto("/admin/documents");
  await expect(row(page, "Документ на машину")).toContainText("Фургон, 5 000 кг");
  await row(page, "Водительское удостоверение").getByRole("button", { name: "Одобрить" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog).toContainText("Иван Водитель");
  await dialog.getByRole("button", { name: "Одобрить" }).click();
  await expect(dialog.getByRole("alert")).toBeVisible();
  await dialog.getByRole("button", { name: "Одобрить" }).click();
  await expect(page.getByText("Водительское удостоверение: одобрено")).toBeVisible();
  await expect(row(page, "Водительское удостоверение")).toHaveCount(0);
  expect(sent[1]).toEqual({ call: `POST /admin/documents/${uuid("e1")}/approve`, match: '"1"', key: sent[0].key, body: null });

  await row(page, "Документ на машину").getByRole("button", { name: "Отклонить" }).click();
  await dialog.getByRole("button", { name: "Отклонить" }).click();
  await expect(dialog.getByText("Напишите причину, до 500 символов.")).toBeVisible();
  await dialog.getByLabel("Причина").fill("Фото обрезано.\nНомер не виден.");
  await dialog.getByRole("button", { name: "Отклонить" }).click();
  await expect(page.getByText("Всё проверено")).toBeVisible();
  expect(sent[2].call).toBe(`POST /admin/documents/${uuid("e2")}/reject`);
  expect(sent[2].body).toEqual({ reason: "Фото обрезано. Номер не виден." });
});

test("a decision about a replaced file refreshes the queue", async ({ page, context }) => {
  let replaced = false;
  await backend(context, {
    roles,
    handle: (route, call) => {
      if (call === "GET /admin/documents") return route.fulfill({ json: { items: [replaced ? item("e3", { format: "Jpeg" }) : item("e1")], nextCursor: null } });
      replaced = true;
      return problem(route, 409, "StateConflict");
    },
  });
  await page.goto("/admin/documents");
  await page.getByRole("button", { name: "Одобрить" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Одобрить" }).click();
  await expect(page.getByText("Решение уже принято или файл заменён")).toBeVisible();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(page.getByText("JPEG")).toBeVisible();
});

test("the queue fits 1280 px, passes accessibility checks and opens the next page", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await backend(context, {
    roles,
    handle: route => {
      const next = new URL(route.request().url()).searchParams.get("cursor") === "next";
      return route.fulfill({ json: next ? { items: [], nextCursor: null } : { items: [item("e1", { ownerName: "Константинопольский ".repeat(5).trim() }), truck], nextCursor: "next" } });
    },
  });
  await page.goto("/admin/documents");
  await expect(page.getByRole("row")).toHaveCount(3);
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
  await page.getByRole("button", { name: /Дал|След|Вперёд/ }).click();
  await expect(page.getByText("На этой странице всё проверено")).toBeVisible();
});
