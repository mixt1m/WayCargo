import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";

export type Application = components["schemas"]["ApplicationView"];
type ApplicationState = components["schemas"]["ApplicationState"];

export const applicationStates: Record<ApplicationState, { label: string; tone: Tone }> = {
  Pending: { label: "Ждёт ответа", tone: "warning" },
  Approved: { label: "Принят", tone: "success" },
  Rejected: { label: "Отклонён", tone: "danger" },
  Withdrawn: { label: "Отозван", tone: "neutral" },
  Expired: { label: "Срок истёк", tone: "neutral" },
  Invalidated: { label: "Закрыт", tone: "danger" },
};

const reasons: Record<string, string> = {
  AnotherApplicationApproved: "Отправитель выбрал другого перевозчика.",
  EligibilityChanged: "Изменился допуск перевозчика или машины.",
  CargoUnavailable: "Груз больше не доступен.",
  CargoRevised: "Отправитель изменил груз.",
  CargoCancelled: "Отправитель отменил груз.",
  CargoExpired: "Закончился срок публикации груза.",
  TermsChanged: "Изменились условия перевозки: маршрут, время или расходы.",
  TripCompleted: "Перевозчик завершил рейс.",
  ProvenInfeasible: "Груз больше не помещается в рейс.",
  NeedsManualReview: "Автоматически проверить размещение груза не удалось.",
  StateConflict: "Груз, рейс или машина стали недоступны.",
  VehicleBusy: "Автомобиль занят в предложенное время.",
  DriverBusy: "У перевозчика есть рейс в предложенное время.",
};

// A shipper writes the reason of a rejection, every other one is a code.
export function reasonText({ state, reason }: Pick<Application, "state" | "reason">): string | undefined {
  if (!reason) return undefined;
  if (state === "Rejected") return reason;
  return state === "Invalidated" ? reasons[reason] ?? "Условия изменились." : undefined;
}

// Identifiers grow with time and the API returns the oldest first.
export const newestFirst = (items: readonly Application[]) => items.toSorted((a, b) => b.id.localeCompare(a.id));

export const decisionMessages = {
  TermsChanged: "Условия изменились, поэтому отклик закрыт. Причина указана в списке.",
  Expired: "Срок отклика закончился.",
  StaleVersion: "Груз, рейс или машина изменились во время проверки. Повторите.",
  StateConflict: "Решение уже принято или груз недоступен. Список обновлён.",
  PreconditionFailed: "Отклик изменился. Список обновлён, проверьте его и повторите.",
  ProviderUnavailable: "Маршрут сейчас не пересчитать: сервис недоступен. Отклик остаётся в силе, повторите позже.",
  QuotaExceeded: "Лимит расчёта маршрутов на сегодня исчерпан. Отклик остаётся в силе до своего срока.",
  VehicleBusy: "Автомобиль занят в предложенное время. Выберите другой отклик или повторите позже.",
  DriverBusy: "У перевозчика есть рейс в предложенное время. Выберите другой отклик или повторите позже.",
};
