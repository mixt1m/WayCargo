// Windows are entered in the local time of the place and travel as UTC.
export const defaultTimeZone = "Europe/Moscow";

const names: Record<string, string> = {
  "Europe/Kaliningrad": "Калининград", "Europe/Moscow": "Москва", "Europe/Volgograd": "Волгоград",
  "Europe/Samara": "Самара", "Europe/Saratov": "Саратов", "Asia/Yekaterinburg": "Екатеринбург", "Asia/Omsk": "Омск",
  "Asia/Novosibirsk": "Новосибирск", "Asia/Krasnoyarsk": "Красноярск", "Asia/Irkutsk": "Иркутск", "Asia/Chita": "Чита",
  "Asia/Yakutsk": "Якутск", "Asia/Vladivostok": "Владивосток", "Asia/Magadan": "Магадан",
  "Asia/Sakhalin": "Сахалин", "Asia/Kamchatka": "Камчатка",
};

export const timeZones = Object.keys(names);

function wallClock(instant: number, timeZone: string): number {
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone, hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit",
  }).formatToParts(new Date(instant));
  const read = (type: string) => Number(parts.find(part => part.type === type)!.value);
  return Date.UTC(read("year"), read("month") - 1, read("day"), read("hour"), read("minute"), read("second"));
}

export function toLocalInput(iso: string, timeZone: string): string {
  return new Date(wallClock(Date.parse(iso), timeZone)).toISOString().slice(0, 16);
}

export function fromLocalInput(value: string, timeZone: string): string | undefined {
  const wall = Date.parse(`${value}Z`);
  if (Number.isNaN(wall)) return undefined;
  // The second pass settles values next to an offset change.
  let instant = wall;
  for (let pass = 0; pass < 2; pass++) instant += wall - wallClock(instant, timeZone);
  return new Date(instant).toISOString();
}

export function timeZoneLabel(timeZone: string): string {
  const offset = new Intl.DateTimeFormat("en-US", { timeZone, timeZoneName: "shortOffset" }).formatToParts(new Date())
    .find(part => part.type === "timeZoneName")!.value.replace("GMT", "UTC");
  return `${names[timeZone] ?? timeZone} (${offset})`;
}
