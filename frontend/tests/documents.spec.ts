import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page } from "@playwright/test";
import type { DocumentDetails } from "../src/features/documents/document-model";
import { formatBytes } from "../src/lib/format";
import { backend, problem, profile } from "./backend";
import { uuid, vehicle } from "./trip-data";

const document = (id: string, change: Partial<DocumentDetails> = {}): DocumentDetails => ({
  id: uuid(id), version: "1", purpose: "DriverLicense", subjectId: profile.id, state: "Pending", format: "Pdf", sizeBytes: 1_240_000,
  createdAt: "2027-02-01T07:00:00Z", current: true, reviewedAt: null, rejectionReason: null, ...change,
});
const pdf = { name: "license.pdf", mimeType: "application/pdf", buffer: Buffer.from("%PDF-1.4") };
const slot = (page: Page, title: string) => page.locator(".document-slot").filter({ hasText: title });

test("file sizes are readable", () => {
  expect([40, 8_450, 340_000, 1_240_000, 10_000_000].map(formatBytes)).toEqual(["0,1 КБ", "8,5 КБ", "0,3 МБ", "1,2 МБ", "10 МБ"]);
});

test("a driver uploads a license and sends the same file again after a rejection", async ({ page, context }) => {
  let documents: DocumentDetails[] = [];
  const uploads: { key: string; body: string }[] = [];
  await backend(context, {
    handle: (route, call) => {
      if (call === "GET /documents/mine") return route.fulfill({ json: { items: documents, nextCursor: null } });
      if (call === "GET /vehicles/mine") return route.fulfill({ json: { items: [], nextCursor: null } });
      if (call !== "POST /documents") return undefined;
      uploads.push({ key: route.request().headers()["idempotency-key"], body: route.request().postDataBuffer()!.toString("latin1") });
      if (uploads.length === 1) return problem(route, 503, "ProviderUnavailable");
      documents = [document(`e${uploads.length}`), ...documents.map(item => ({ ...item, current: false }))];
      return route.fulfill({ status: 201, json: documents[0] });
    },
  });
  await page.goto("/carrier/documents");
  const license = slot(page, "Водительское удостоверение");
  await expect(license.getByText("Не загружен")).toBeVisible();
  await expect(page.getByRole("link", { name: "добавите автомобиль" })).toBeVisible();

  await license.getByRole("button", { name: "Загрузить" }).click();
  const dialog = page.getByRole("dialog");
  const submit = dialog.getByRole("button", { name: "Загрузить" });
  await expect(dialog.getByText("только учебный файл")).toBeVisible();
  await submit.click();
  await expect(dialog.getByText("Выберите файл.")).toBeVisible();
  await dialog.getByLabel("Файл", { exact: true }).setInputFiles(pdf);
  await submit.click();
  await expect(dialog.getByText("недоступен. Повторите позже")).toBeVisible();
  await submit.click();
  await expect(dialog).toHaveCount(0);
  await expect(license.getByText("На проверке")).toBeVisible();
  expect(uploads[0].key).toBe(uploads[1].key);
  expect(uploads[1].body).toContain("DriverLicense");
  expect(uploads[1].body).toContain(profile.id);

  documents = [document("e2", { state: "Rejected", rejectionReason: "Фото обрезано" })];
  await page.reload();
  await expect(license.getByText("Причина отказа: Фото обрезано")).toBeVisible();
  await license.getByRole("button", { name: "Заменить" }).click();
  await dialog.getByLabel("Файл", { exact: true }).setInputFiles(pdf);
  await dialog.getByRole("button", { name: "Заменить" }).click();
  await expect(license.getByText("На проверке")).toBeVisible();
  await expect(page.getByRole("row").filter({ hasText: "Заменён" })).toHaveCount(1);
  expect(uploads[2].key).not.toBe(uploads[1].key);
});

test("replacing an approved document warns and takes the admission away", async ({ page, context }) => {
  let replaced = false;
  const own = (change: Partial<DocumentDetails> = {}) => document("e1", { purpose: "VehicleDocument", subjectId: vehicle.id, state: "Approved", ...change });
  await backend(context, {
    handle: (route, call) => {
      if (call === "GET /documents/mine") {
        return route.fulfill({ json: { items: [...replaced ? [own({ id: uuid("e2"), state: "Pending" })] : [], own({ current: !replaced }), document("e3", { state: "Approved" })], nextCursor: null } });
      }
      if (call === `GET /vehicles/${vehicle.id}`) return route.fulfill({ json: { vehicle: { ...vehicle, driverId: profile.id }, eligible: !replaced }, headers: { ETag: '"2"' } });
      if (call !== "POST /documents") return undefined;
      replaced = true;
      return route.fulfill({ status: 201, json: own({ id: uuid("e2"), state: "Pending" }) });
    },
  });
  await page.goto(`/carrier/fleet/${vehicle.id}`);
  await expect(page.getByText("Подтверждён")).toBeVisible();
  const paper = slot(page, "Документ на машину");
  await expect(paper.getByText("Одобрен")).toBeVisible();
  await expect(slot(page, "Водительское удостоверение").getByText("Одобрен")).toBeVisible();
  await paper.getByRole("button", { name: "Заменить" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByText("Одобрение старого файла пропадёт")).toBeVisible();
  await dialog.getByLabel("Файл", { exact: true }).setInputFiles(pdf);
  await dialog.getByRole("button", { name: "Заменить" }).click();
  await expect(paper.getByText("На проверке")).toBeVisible();
  await expect(page.getByText("Подтверждён")).toHaveCount(0);
});

test("the section fits 1280 px, passes accessibility checks and downloads a file", async ({ page, context }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  const order = uuid("f0");
  await backend(context, {
    handle: (route, call) => {
      if (call === `GET /documents/${uuid("e5")}/download-url`) return route.fulfill({ json: { url: "https://files.test/act", expiresAt: "2027-03-02T08:00:00Z" } });
      return route.fulfill({ json: call === "GET /vehicles/mine" ? { items: [vehicle, { ...vehicle, id: uuid("d2"), active: false }], nextCursor: null } : { items: [
        document("e5", { purpose: "DeliveryEvidence", subjectId: order, state: "Available", format: "Jpeg" }),
        document("e4", { state: "Rejected", rejectionReason: "Файл не читается. ".repeat(12) }),
        document("e2", { purpose: "VehicleDocument", subjectId: uuid("d2"), state: "Approved" })], nextCursor: null } });
    },
  });
  await context.route("https://files.test/**", route => route.fulfill({ body: "x", headers: { "Content-Disposition": "attachment; filename=act.jpg" } }));
  await page.goto("/carrier/documents");
  await expect(page.locator(".document-slot")).toHaveCount(2);
  await expect(page.getByRole("link", { name: "Открыть заказ" })).toHaveAttribute("href", `/carrier/orders/${order}`);
  expect(await page.evaluate(() => window.document.documentElement.scrollWidth)).toBe(1280);
  expect((await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze()).violations).toEqual([]);
  const download = page.waitForEvent("download");
  await page.getByRole("row").filter({ hasText: "Подтверждение доставки" }).getByRole("button", { name: "Скачать" }).click();
  expect((await download).suggestedFilename()).toBe("act.jpg");
});
