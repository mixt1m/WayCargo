import type { components } from "@/api/generated/waycargo-v1";
import type { Workspace } from "@/components/layout/navigation";

export type Notification = components["schemas"]["Notification"];

// The API tells neither the side of the reader nor a name, so the texts suit both the carrier and the shipper.
const titles: Record<string, string> = {
  "cargo.published.v1": "Груз опубликован",
  "cargo.revised.v1": "Условия груза изменены",
  "cargo.assigned.v1": "Для груза выбран перевозчик",
  "cargo.republished.v1": "Груз снова в поиске перевозчика",
  "cargo.completed.v1": "Перевозка груза завершена",
  "cargo.cancelled.v1": "Груз снят с публикации",
  "cargo.expired.v1": "Срок публикации груза закончился",
  "application.submitted.v1": "Подан отклик на груз",
  "application.approved.v1": "Отклик принят",
  "application.rejected.v1": "Отклик отклонён",
  "application.withdrawn.v1": "Отклик отозван",
  "application.expired.v1": "Срок отклика закончился",
  "application.invalidated.v1": "Отклик закрыт: условия изменились",
  "order.confirmed.v1": "Создан новый заказ",
  "order.loaded.v1": "Груз погружен",
  "order.in-transit.v1": "Груз в пути",
  "order.delivered.v1": "Груз доставлен",
  "order.closed.v1": "Заказ завершён",
  "order.cancelled.v1": "Заказ отменён",
  "dispute.opened.v1": "По заказу открыт спор",
  "dispute.resolved.v1": "Спор по заказу решён",
  "review.moderated.v1": "Администратор изменил видимость отзыва",
};

export function notificationTitle({ type, outcome }: Notification): string {
  if (type.startsWith("document.")) return outcome === "Approved" ? "Документ одобрен" : outcome === "Rejected" ? "Документ отклонён" : "Документ проверен";
  const knownType = type.startsWith("application.") && type.endsWith(".v2") ? `${type.slice(0, -1)}1` : type;
  return titles[knownType] ?? "Новое событие";
}

// A review names only itself, not its order, so it has no page to open.
export function notificationHref({ type, resourceId }: Notification, workspace: Workspace): string | undefined {
  switch (type.split(".")[0]) {
    case "cargo": return `/shipper/cargo/${resourceId}`;
    case "application": return `/${workspace}/applications`;
    case "order": return `/${workspace}/orders/${resourceId}`;
    case "dispute": return `/${workspace}/disputes/${resourceId}`;
    case "document": return "/carrier/documents";
    default: return undefined;
  }
}
