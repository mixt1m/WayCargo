import { mkdir } from "node:fs/promises";
import { join } from "node:path";
import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";

const resolutions = [
  { width: 1920, height: 1080 },
  { width: 1440, height: 900 },
  { width: 1366, height: 768 },
  { width: 1280, height: 800 },
];

for (const viewport of resolutions) {
  test(`desktop ${viewport.width}×${viewport.height}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const errors: string[] = [];
    page.on("pageerror", error => errors.push(error.message));
    await page.goto("/prototype");
    await expect(page.getByRole("heading", { name: "Обзор" })).toBeVisible();
    await expect(page.getByText("Демонстрационные данные")).toBeVisible();
    await expect(page.getByRole("table", { name: "Активные рейсы" })).toBeVisible();
    await expect(page.getByRole("progressbar")).toHaveCount(3);
    await page.evaluate(() => document.fonts.ready.then(() => undefined));
    const geometry = await page.evaluate(() => {
      const sidebar = document.querySelector(".sidebar")!.getBoundingClientRect();
      const workspace = document.querySelector(".workspace")!.getBoundingClientRect();
      return {
        fullWidth: document.documentElement.scrollWidth,
        sidebarRight: sidebar.right,
        workspaceLeft: workspace.left,
        tableOverflows: Array.from(document.querySelectorAll(".table-scroll")).some(node => node.scrollWidth > node.clientWidth),
        panelsBottom: document.querySelector(".dashboard-grid")!.getBoundingClientRect().bottom,
        localFont: document.fonts.check('16px "Manrope Variable"', "Рейс"),
      };
    });
    expect(geometry.fullWidth).toBe(viewport.width);
    expect(geometry.sidebarRight).toBe(geometry.workspaceLeft);
    expect(geometry.tableOverflows).toBe(false);
    expect(geometry.panelsBottom).toBeLessThanOrEqual(viewport.height);
    expect(geometry.localFont).toBe(true);
    expect(errors).toEqual([]);

    const directory = process.env.WAYCARGO_SCREENSHOTS;
    if (directory) {
      await mkdir(directory, { recursive: true });
      await page.screenshot({ path: join(directory, `overview-${viewport.width}x${viewport.height}.png`) });
    }
  });
}

test("keyboard navigation, workspace switch and dialog focus", async ({ page }) => {
  await page.goto("/prototype");
  await page.keyboard.press("Tab");
  await expect(page.getByRole("link", { name: "К содержимому" })).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("main")).toBeFocused();

  const switcher = page.getByRole("button", { name: "Перевозчик", exact: true });
  await switcher.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("menu")).toBeVisible();
  // The menu moves focus to its first item after opening.
  await expect(page.getByRole("menuitemradio", { name: "Перевозчик" })).toBeFocused();
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("menuitemradio", { name: "Отправитель" })).toBeFocused();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("button", { name: "Мои грузы" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Обзор" })).toHaveAttribute("aria-current", "page");

  await page.getByRole("button", { name: "Отправитель", exact: true }).click();
  await page.getByRole("menuitemradio", { name: "Перевозчик" }).click();
  const recommendation = page.getByRole("button", { name: "Рекомендация «Упаковка на палетах»" });
  await recommendation.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("dialog")).toBeVisible();
  await expect(page.getByRole("button", { name: "Закрыть" })).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(recommendation).toBeFocused();

  await page.getByRole("button", { name: "Все рейсы" }).click();
  await expect(page.getByRole("heading", { name: "Мои рейсы" })).toBeVisible();
  await page.getByRole("button", { name: "К обзору" }).click();
  await expect(page.getByRole("heading", { name: "Обзор" })).toBeVisible();
});

test("overview passes automated accessibility checks", async ({ page }) => {
  await page.goto("/prototype");
  await expect(page.getByRole("heading", { name: "Обзор" })).toBeVisible();
  const results = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  expect(results.violations).toEqual([]);
});
