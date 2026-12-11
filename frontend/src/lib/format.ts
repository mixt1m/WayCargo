const dateLocale = "ru-RU";

export function formatDateTime(isoUtc: string, timeZone: string): string {
  return new Intl.DateTimeFormat(dateLocale, { dateStyle: "medium", timeStyle: "short", timeZone }).format(new Date(isoUtc));
}

export function formatRubles(money: { amount: string; currency: "RUB" }): string {
  const match = /^(-?)(\d+)\.(\d{2})$/.exec(money.amount);
  if (!match) throw new RangeError("Ожидалась денежная строка с двумя десятичными знаками.");

  const [, sign, whole, cents] = match;
  const integer = new Intl.NumberFormat(dateLocale).format(BigInt(whole));
  return `${sign ? "−" : ""}${integer},${cents}\u00a0₽`;
}
