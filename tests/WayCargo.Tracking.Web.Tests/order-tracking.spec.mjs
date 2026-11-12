import { expect, test } from "@playwright/test";

const separator = "\u001e";

test("recovers from unexpected stream errors on the same socket and stops retrying after revocation", async ({ page }) => {
  const streams = [];
  let sockets = 0;
  await page.route("**/hubs/tracking/negotiate?*", route => route.fulfill({ json: {
    negotiateVersion: 1,
    connectionId: "test",
    connectionToken: "test",
    availableTransports: [{ transport: "WebSockets", transferFormats: ["Text"] }],
  } }));
  await page.routeWebSocket("**/hubs/tracking?*", socket => {
    sockets++;
    socket.onMessage(frame => {
      for (const payload of String(frame).split(separator).filter(Boolean)) {
        const message = JSON.parse(payload);
        if (message.protocol) send(socket, {});
        if (message.type === 4) streams.push({ socket, invocationId: message.invocationId });
      }
    });
  });
  await page.clock.install();
  await page.goto("/");
  await expect.poll(() => streams.length).toBe(1);

  const update = page.getByText("Последнее обновление:", { exact: false });
  snapshot(streams[0], "2026-12-09T12:00:00Z");
  await expect(update).toBeVisible();

  for (const attempt of [0, 1]) {
    complete(streams[attempt], "An unexpected error occurred on the server.");
    await expect(page.getByText("Связь с сервисом прервана. Переподключаемся.")).toBeVisible();
    await expect(update).toHaveCount(0);
    await page.clock.fastForward(5_100);
    await expect.poll(() => streams.length).toBe(attempt + 2);
    expect(sockets).toBe(1);
  }

  snapshot(streams[2], "2026-12-09T12:01:00Z");
  await expect(page.getByText("Подключено.", { exact: true })).toBeVisible();
  await expect(update.getByText(/.*/, { selector: "time" })).toHaveAttribute("datetime", "2026-12-09T12:01:00Z");

  complete(streams[2], "An unexpected error occurred invoking 'WatchOrder' on the server. HubException: NotFound");
  await expect(page.getByText("Позиция по заказу недоступна.")).toBeVisible();
  await expect(update).toHaveCount(0);
  await page.clock.fastForward(10_000);
  expect(streams).toHaveLength(3);
  expect(sockets).toBe(1);
});

function send(socket, message) {
  socket.send(JSON.stringify(message) + separator);
}

function snapshot({ socket, invocationId }, recordedAt) {
  send(socket, { type: 2, invocationId, item: {
    position: { id: "1", recordedAt, location: { latitude: 55, longitude: 37 } },
    isStale: false,
    staleAfterSeconds: 60,
  } });
}

function complete({ socket, invocationId }, error) {
  send(socket, { type: 3, invocationId, error });
}
