import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import type { Trip } from "@/features/trips/trip-model";
import { exactDuration, formatKilometres } from "@/lib/format";
import type { Point } from "@/lib/place";

type Schemas = components["schemas"];
export type Job = Schemas["JobView"];
export type Recommendation = Schemas["RecommendationSummary"];
export type RecommendationDetail = Schemas["RecommendationView"];
export type CargoCard = Schemas["CargoCard"];

export const isRunning = (job: Job) => job.state === "Queued" || job.state === "Running";

export const jobStates: Record<Job["state"], { label: string; tone: Tone }> = {
  Queued: { label: "В очереди", tone: "accent" },
  Running: { label: "Ищем грузы", tone: "accent" },
  Partial: { label: "Частичный результат", tone: "warning" },
  Completed: { label: "Поиск закончен", tone: "success" },
  Cancelled: { label: "Поиск остановлен", tone: "neutral" },
  Failed: { label: "Поиск прерван", tone: "danger" },
};

const reasons: Record<string, string> = {
  CandidateDeadline: "Часть грузов осталась без оценки. Повторный расчёт этих грузов исчерпал время прохода.",
  DeadlineWithoutProgress: "Повторный проход исчерпал время до следующего сохранения. Показаны сохранённые результаты.",
  ProviderTimeout: "Сервис маршрутов не ответил вовремя. Продолжите позже.",
  Deadline: "Закончилось время на один проход. Продолжите, чтобы проверить остальные.",
  CandidateBudget: "За один проход проверяется ограниченное число грузов. Продолжите, чтобы проверить остальные.",
  VariantBudget: "Часть вариантов не проверена в пределах лимита расчёта. Показаны проверенные рекомендации.",
  PackingBudget: "Для части вариантов не удалось проверить укладку в отведённом бюджете. Доступны проверенные рекомендации.",
  RouteStopLimit: "Для части грузов маршрут потребовал больше остановок, чем поддерживает поиск.",
  DailyCreditBudget: "Суточный лимит сервиса маршрутов исчерпан. Продолжите после 00:00 UTC.",
  RequestRateLimit: "Слишком много расчётов маршрутов одновременно. Повторите через несколько секунд.",
  ProviderRateLimit: "Сервис маршрутов временно ограничил запросы. Продолжите позже.",
  LeaseExpired: "Расчёт прервался. Продолжите с того же места.",
  ProviderUnavailable: "Сервис маршрутов недоступен. Продолжите позже.",
  InvalidProviderResponse: "Сервис маршрутов ответил с ошибкой. Продолжите позже.",
  QuotaExceeded: "Лимит расчёта маршрутов исчерпан. Продолжите позже.",
  StaleVersion: "Рейс или машина изменились. Начните новый поиск.",
  StateConflict: "Рейс уже не запланирован и не в пути, либо машина отключена.",
  Forbidden: "Нет допуска: нужны одобренные документы водителя и машины.",
};
export const canContinue = (job: Job) => job.state === "Partial" &&
  !["VariantBudget", "PackingBudget", "RouteStopLimit", "CandidateDeadline", "DeadlineWithoutProgress", "StaleVersion"]
    .includes(job.reason ?? "");
export function reasonText(reason: string, state: Job["state"]) {
  const text = reasons[reason] ?? "Начните новый поиск.";
  return state === "Partial" ? text : text.replace(/Продолжите позже\./, "Начните новый поиск позже.");
}

export const manualReasons: Record<string, string> = {
  ProvenInfeasible: "По проверенным характеристикам груз не подходит автомобилю или не помещается с учётом уже занятого места.",
  NoRoute: "Допустимый маршрут не найден. Проверьте окна груза, срок завершения рейса и пределы крюка и дополнительного времени.",
  NotFoundWithinBudget: "За отведённое время или число попыток подходящий план не найден.",
  NeedsManualReview: "Условия перевозки требуют экспертной проверки.",
  UnsupportedProfile: "Для такого грузового автомобиля сервис не может построить маршрут.",
  StaleVersion: "Груз, автомобиль или рейс изменились. Проверьте пару заново.",
  Expired: "Срок публикации груза или расчёта истёк.",
  NotFound: "Груз или рейс больше недоступен.",
  Forbidden: "Нет доступа к расчёту. Проверьте права аккаунта и допуск водителя и автомобиля.",
  StateConflict: "Рейс или автомобиль сейчас недоступен для подбора. Обновите список рейсов.",
  ProviderUnavailable: "Сервис маршрутов временно недоступен. Повторите позже.",
  InvalidProviderResponse: "Сервис маршрутов временно не может выполнить расчёт. Повторите позже.",
  QuotaExceeded: "Достигнут лимит расчётов. Повторите позже.",
};

export const primaryReasons: Record<string, string> = {
  ...manualReasons,
  VehicleBusy: "Автомобиль занят в выбранное время. Выберите другой автомобиль или измените время.",
  DriverBusy: "У вас уже есть рейс в выбранное время. Измените время выезда или завершения перевозки.",
  ProvenInfeasible: "Груз несовместим с выбранным автомобилем или не помещается с учётом допустимой нагрузки.",
  NoRoute: "Допустимый маршрут не найден. Проверьте окна груза, время выезда, перерывы и срок завершения.",
  NotFoundWithinBudget: "В пределах бюджета расчёта допустимость перевозки установить не удалось.",
  StaleVersion: "Изменились данные груза, автомобиля или допуска. Выполните новый расчёт.",
  Expired: "Срок расчёта, публикации или время выезда истекли.",
  NotFound: "Груз, автомобиль или расчёт больше недоступен.",
  Unauthorized: "Сессия завершилась. Войдите снова.",
  StateConflict: "Груз снят с публикации или автомобиль больше недоступен. Проверьте выбранные данные.",
  InvalidInput: "Проверьте время выезда, срок завершения, перерывы и параметры расходов.",
  QuotaExceeded: "Достигнут лимит расчётов маршрута. Повторите позже.",
};

const warnings: Record<string, string> = {
  TruckLengthAndWidthNotVerified: "Ограничения по длине и ширине машины сервис маршрутов не проверял.",
  DomesticRouteUnconfirmed: "Не подтверждено, что маршрут целиком идёт по России.",
  TerritoryUnknown: "Не подтверждено, что маршрут целиком идёт по России.",
  Ferry: "На маршруте есть паром.",
  FerryUnknown: "Неизвестно, есть ли на маршруте паром.",
};
export const warningList = (codes: string[]) => [...new Set(codes.map(code => warnings[code]).filter(text => text !== undefined))];

export const detour = (meters: string) => {
  const value = Number(meters);
  const absolute = Math.abs(value);
  const distance = absolute < 100 ? `${absolute} м` : formatKilometres(String(absolute));
  return value < 0 ? `короче на ${distance}` : value > 0 ? `крюк ${distance}` : "без крюка";
};
export const delay = (seconds: string) => Number(seconds) < 0 ? `раньше на ${exactDuration(seconds.slice(1))}`
  : Number(seconds) > 0 ? `дольше на ${exactDuration(seconds)}` : "без задержки";

export const routeLines = (route: NonNullable<RecommendationDetail["route"]>): Point[][] =>
  route.coordinates.map(line => line.map(([longitude, latitude]) => ({ latitude, longitude })));

type Estimate = RecommendationDetail["stops"][number];
type PlannedStop = NonNullable<Trip["plan"]>["stops"][number]["stop"];

export function matchStops(stops: Estimate[], plan: Trip["plan"]): { estimate: Estimate; planned?: PlannedStop }[] {
  const left = plan?.stops.map(({ stop }) => stop) ?? [];
  const same = (time: string, other: string) => Date.parse(time) === Date.parse(other);
  return stops.map(estimate => {
    const next = left[0];
    const matches = estimate.stopId ? next?.id === estimate.stopId
      : next?.kind === estimate.kind && next.visit.place.timeZoneId === estimate.zone &&
        same(next.visit.window.start, estimate.window.start) && same(next.visit.window.end, estimate.window.end);
    return { estimate, planned: matches ? left.shift() : undefined };
  });
}
