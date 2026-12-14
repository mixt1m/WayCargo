import type { components } from "@/api/generated/waycargo-v1";
import { exactDuration, formatDateTime, formatRubles } from "@/lib/format";
import { timeZoneLabel } from "@/lib/time-zones";

type Schemas = components["schemas"];
type Money = Schemas["Money"];
type TripCosts = Schemas["TripCosts"];
type TripTime = Schemas["TripTime"];

export function TripTimeDetails({ time, total, driving, difference = false }: {
  time?: TripTime | null; total?: string; driving: string; difference?: boolean;
}) {
  const duration = time?.totalSeconds ?? total;
  const format = (seconds: string) => `${difference && Number(seconds) > 0 ? "+" : ""}${exactDuration(seconds)}`;
  return <>
    <dl className="details">
      {duration !== undefined && <div><dt>{difference ? "Изменение общей длительности" : "Общая длительность"}</dt><dd>{format(duration)}</dd></div>}
      <div><dt>Движение</dt><dd>{format(time?.drivingSeconds ?? driving)}</dd></div>
      {time && <>
        <div><dt>Ожидание</dt><dd>{format(time.waitingSeconds)}</dd></div>
        <div><dt>Обслуживание</dt><dd>{format(time.serviceSeconds)}</dd></div>
        <div><dt>Перерывы и недоступность</dt><dd>{format(time.otherSeconds)}</dd></div>
      </>}
    </dl>
    {!time && <p className="muted text-small">Подробная разбивка времени отсутствует.</p>}
  </>;
}

const articles = [
  ["Fuel", "fuel", "Топливо"],
  ["Operating", "operating", "Эксплуатация автомобиля"],
  ["Driving", "driving", "Время за рулём"],
  ["ServiceWait", "serviceWait", "Ожидание, обслуживание и перерывы"],
  ["Toll", "toll", "Платные дороги"],
] as const;

export function TripCostDetails({ costs, missing, details, price, profit, afterKnown, difference = false }: {
  costs: Money; missing: string[]; details?: TripCosts | null; price?: Money;
  profit?: Money | null; afterKnown?: Money | null; difference?: boolean;
}) {
  const unknown = missing.length >= articles.length;
  const title = difference ? "Изменение расходов" : "Расходы";
  return <>
    <dl className="details">
      {price && <div><dt>Цена перевозки</dt><dd>{formatRubles(price)}</dd></div>}
      <div><dt>{missing.length ? `${title} · известная часть` : title}</dt>
        <dd>{unknown ? "Нет данных для расчёта" : formatRubles(costs)}</dd></div>
      {profit ? <div><dt>Расчётная прибыль</dt><dd>{formatRubles(profit)}</dd></div>
        : !unknown && afterKnown && <div><dt>Сумма после известных расходов</dt><dd>{formatRubles(afterKnown)}</dd></div>}
    </dl>
    {details ? <details className="more">
      <summary>Статьи расходов</summary>
      <dl className="details">{articles.map(([code, field, label]) => {
        const amount = details[field];
        return <div key={code}><dt>{label}</dt><dd>{amount == null ? "Нет данных" : formatArticle(amount)}</dd></div>;
      })}</dl>
      <p className="muted text-small">Итог округлён после сложения. Сумма отображаемых статей может отличаться из-за округления.</p>
    </details> : <p className="muted text-small">Подробная разбивка расходов отсутствует.
      {missing.length > 0 && ` Нет данных по статьям: ${articles.filter(([code]) => missing.includes(code)).map(([, , label]) => label.toLowerCase()).join(", ")}.`}
    </p>}
  </>;
}

function formatArticle(amount: string): string {
  const [whole, cents = ""] = amount.split(".");
  return formatRubles({ amount: `${whole}.${cents.padEnd(2, "0")}`, currency: "RUB" });
}

export function StopScheduleDetails({ arrival, departure, zone, timing, actualAt, state, kind }: {
  arrival: string; departure: string; zone: string; timing?: Schemas["StopTiming"] | null;
  actualAt?: string | null; state?: Schemas["StopState"] | null; kind: Schemas["StopKind"];
}) {
  const time = (value: string) => formatDateTime(value, zone);
  return <>
    <p><span className="muted">План · {timeZoneLabel(zone)}</span></p>
    <p>{arrival === departure ? `Прибытие и отправление ${time(arrival)}`
      : `Прибытие ${time(arrival)} · Отправление ${time(departure)}`}</p>
    {timing ? <>
      {timing.waitingSeconds && Number(timing.waitingSeconds) > 0 && <p>
        Ожидание {exactDuration(timing.waitingSeconds)}
        {Number(timing.windowWaitSeconds) > 0 && ` · до окна ${exactDuration(timing.windowWaitSeconds)}`}
        {Number(timing.slotWaitSeconds) > 0 && ` · до свободного интервала ${exactDuration(timing.slotWaitSeconds)}`}
      </p>}
      {Number(timing.serviceSeconds) > 0 && <p>
        {kind === "Break" ? "Перерыв" : "Обслуживание"} {exactDuration(timing.serviceSeconds)} · начало {time(timing.serviceStart)} · окончание {time(timing.serviceEnd)}
      </p>}
    </> : <p className="muted text-small">Подробное расписание отсутствует.</p>}
    {actualAt && <p>{state === "Completed" ? "Фактическое выполнение" : state === "Arrived" ?
      "Фактическое прибытие" : "Фактическая отметка"} {time(actualAt)}</p>}
  </>;
}
