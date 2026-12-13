import type { components } from "@/api/generated/waycargo-v1";
import type { Tone } from "@/components/ui/primitives";
import type { Trip } from "@/features/trips/trip-model";
import { formatDuration, formatKilometres } from "@/lib/format";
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
  Partial: { label: "Проверены не все грузы", tone: "warning" },
  Completed: { label: "Поиск закончен", tone: "success" },
  Cancelled: { label: "Поиск остановлен", tone: "neutral" },
  Failed: { label: "Поиск прерван", tone: "danger" },
};

const reasons: Record<string, string> = {
  Deadline: "Закончилось время на один проход. Продолжите, чтобы проверить остальные.",
  CandidateBudget: "За один проход проверяется ограниченное число грузов. Продолжите, чтобы проверить остальные.",
  LeaseExpired: "Расчёт прервался. Продолжите с того же места.",
  ProviderUnavailable: "Сервис маршрутов недоступен. Продолжите позже.",
  InvalidProviderResponse: "Сервис маршрутов ответил с ошибкой. Продолжите позже.",
  QuotaExceeded: "Лимит расчёта маршрутов исчерпан. Продолжите позже.",
  StaleVersion: "Рейс или машина изменились. Начните новый поиск.",
  StateConflict: "Рейс уже не запланирован и не в пути, либо машина отключена.",
  Forbidden: "Нет допуска: нужны одобренные документы водителя и машины.",
};
export const reasonText = (reason: string) => reasons[reason] ?? "Начните новый поиск.";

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

const rejections: Record<string, string> = {
  NoRoute: "Не успеть или слишком большой крюк",
  ProvenInfeasible: "Не помещается или не подходит машине",
  NotFoundWithinBudget: "Не нашлось способа уложить груз",
  NeedsManualReview: "Особые условия, автоматически не проверить",
  UnsupportedProfile: "Маршрут для этой машины не строится",
  UnavailableCargo: "Уже снят с публикации",
  ProjectionStale: "Только что изменён отправителем",
  Expired: "Истёк срок публикации",
  StateConflict: "Уже недоступен",
};
export const rejectionList = (job: Job) => Object.entries(job.rejected).sort((a, b) => b[1] - a[1])
  .map(([code, count]) => ({ text: rejections[code] ?? "Не подошёл по другой причине", count }));

// A changed trip hides old results, although the job still counts them as found.
export const foundCount = (job: Job) => job.processed - Object.values(job.rejected).reduce((sum, count) => sum + count, 0);

const costs: Record<string, string> = {
  Fuel: "топливо", Operating: "износ и обслуживание", Driving: "время за рулём", ServiceWait: "ожидание", Toll: "платные дороги",
};
export const missingCosts = (codes: string[]) => codes.map(code => costs[code] ?? "другие расходы").join(", ");

const warnings: Record<string, string> = {
  TruckLengthAndWidthNotVerified: "Ограничения по длине и ширине машины сервис маршрутов не проверял.",
  DomesticRouteUnconfirmed: "Не подтверждено, что маршрут целиком идёт по России.",
  TerritoryUnknown: "Не подтверждено, что маршрут целиком идёт по России.",
  Ferry: "На маршруте есть паром.",
  FerryUnknown: "Неизвестно, есть ли на маршруте паром.",
};
export const warningList = (codes: string[]) => [...new Set(codes.map(code => warnings[code]).filter(text => text !== undefined))];

export const detour = (meters: string) => Number(meters) > 0 ? `крюк ${formatKilometres(meters)}` : "без крюка";
export const delay = (seconds: string) => Number(seconds) >= 30 ? `дольше на ${formatDuration(seconds)}` : "без задержки";

export const routeLines = (route: NonNullable<RecommendationDetail["route"]>): Point[][] =>
  route.coordinates.map(line => line.map(([longitude, latitude]) => ({ latitude, longitude })));

type Estimate = RecommendationDetail["stops"][number];
type PlannedStop = NonNullable<Trip["plan"]>["stops"][number]["stop"];

// The answer names no stops. The planned ones keep their order, so whatever does not match them is the new cargo.
export function matchStops(stops: Estimate[], plan: Trip["plan"]): { estimate: Estimate; planned?: PlannedStop }[] {
  const left = plan?.stops.map(({ stop }) => stop) ?? [];
  const same = (time: string, other: string) => Date.parse(time) === Date.parse(other);
  return stops.map(estimate => {
    const next = left[0];
    const planned = next?.kind === estimate.kind && next.visit.place.timeZoneId === estimate.zone &&
      same(next.visit.window.start, estimate.window.start) && same(next.visit.window.end, estimate.window.end) ? left.shift() : undefined;
    return { estimate, planned };
  });
}
