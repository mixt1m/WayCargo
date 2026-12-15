const dateLocale = "ru-RU";

export function formatDateTime(isoUtc: string, timeZone: string): string {
  return new Intl.DateTimeFormat(dateLocale, { dateStyle: "medium", timeStyle: "short", timeZone }).format(new Date(isoUtc));
}

// The viewer's own clock, for events that happen now.
export const formatClock = (isoUtc: string) => new Date(isoUtc).toLocaleTimeString(dateLocale);

// Wire decimals stay strings: "1240.500" becomes "1 240,5".
export function formatDecimal(value: string): string {
  const [whole, fraction = ""] = value.split(".");
  const digits = fraction.replace(/0+$/, "");
  return `${new Intl.NumberFormat(dateLocale).format(BigInt(whole))}${digits && `,${digits}`}`;
}

export const formatCelsius = (value: string) => value.replace(/\.0+$/, "").replace(".", ",").replace("-", "−");

export function formatWindow(window: { start: string; end: string }, timeZone: string): string {
  const day = new Intl.DateTimeFormat(dateLocale, { day: "numeric", month: "short", timeZone });
  const time = new Intl.DateTimeFormat(dateLocale, { hour: "2-digit", minute: "2-digit", timeZone });
  const [start, end] = [new Date(window.start), new Date(window.end)];
  const sameDay = day.format(start) === day.format(end) && end.getTime() - start.getTime() < 86_400_000;
  return `${day.format(start)}, ${time.format(start)} – ${sameDay ? "" : `${day.format(end)}, `}${time.format(end)}`;
}

export function formatRubles(money: { amount: string; currency: "RUB" }): string {
  const match = /^(-?)(\d+)\.(\d{2})$/.exec(money.amount);
  if (!match) throw new RangeError("Ожидалась денежная строка с двумя десятичными знаками.");

  const [, sign, whole, cents] = match;
  const integer = new Intl.NumberFormat(dateLocale).format(BigInt(whole));
  return `${sign ? "−" : ""}${integer},${cents}\u00a0₽`;
}

export const formatKilometres = (meters: string) =>
  `${new Intl.NumberFormat(dateLocale, { maximumFractionDigits: Number(meters) < 10_000 ? 1 : 0 }).format(Number(meters) / 1000)} км`;

export const formatBytes = (bytes: number) => {
  const [value, unit] = bytes < 100_000 ? [bytes / 1000, "КБ"] : [bytes / 1_000_000, "МБ"];
  return `${new Intl.NumberFormat(dateLocale, { maximumFractionDigits: 1 }).format(Math.max(value, 0.1))} ${unit}`;
};

export function formatDuration(seconds: string): string {
  const minutes = Math.round(Number(seconds) / 60);
  const hours = Math.floor(minutes / 60);
  return [hours > 0 && `${hours} ч`, (minutes % 60 > 0 || !hours) && `${minutes % 60} мин`].filter(Boolean).join(" ");
}

export function exactDuration(seconds: string): string {
  const value = Number(seconds);
  const duration = Math.abs(value);
  const hours = Math.floor(duration / 3600);
  const minutes = Math.floor(duration / 60) % 60;
  const remainder = duration % 60;
  const parts = [hours && `${hours} ч`, minutes && `${minutes} мин`, remainder && `${remainder} с`].filter(Boolean);
  return `${value < 0 ? "−" : ""}${parts.join(" ") || "0 с"}`;
}
