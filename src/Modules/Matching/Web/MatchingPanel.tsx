import { useEffect, useState } from "react";
import type { MultiLineString } from "geojson";
import { RoutingMap } from "../../Routing/Web/RoutingMap";
import type { Point } from "../../Routing/Web/routing-api";
import type { Job, MatchingApi, Recommendation, RecommendationDetail } from "./matching-api";

const labels: Record<string,string> = {
  Queued:"В очереди", Running:"Идёт расчёт", Partial:"Частичные результаты", Completed:"Поиск завершён",
  Cancelled:"Поиск отменён", Failed:"Поиск прерван", Deadline:"Истекло время расчёта",
  CandidateDeadline:"Часть грузов осталась без оценки после повторного истечения времени",
  DeadlineWithoutProgress:"Повторный проход прервался до сохранения прогресса",
  ProviderTimeout:"Сервис маршрутов не ответил вовремя",
  CandidateBudget:"Достигнут лимит грузов за проход", NeedsManualReview:"Нужна ручная проверка",
  NotFoundWithinBudget:"В пределах бюджета план не найден", ProvenInfeasible:"Нарушены физические ограничения",
  NoRoute:"Маршрут или расписание недопустимы", Fuel:"топливо", Operating:"эксплуатация",
  Driving:"время движения", ServiceWait:"ожидание и обслуживание", Toll:"платные дороги",
  TerritoryUnknown:"Проезд целиком по РФ не подтверждён", Ferry:"Есть паром", FerryUnknown:"Наличие парома неизвестно",
  TruckLengthAndWidthNotVerified:"Длина и ширина машины не проверены маршрутизатором",
  Start:"Старт", End:"Финиш", Break:"Отдых", Pickup:"Погрузка", Delivery:"Выгрузка", Waypoint:"Остановка",
  ProviderUnavailable:"Сервис временно недоступен", QuotaExceeded:"Достигнут лимит запросов",
  StaleVersion:"Рейс или машина изменились, начните новый поиск", Expired:"Истёк срок действия",
  Forbidden:"Нет допуска к подбору для этого водителя и машины", PreconditionFailed:"Состояние задания изменилось",
  UnavailableCargo:"Груз больше не опубликован", InvalidProviderResponse:"Ошибка ответа картографического сервиса",
  ProjectionStale:"Обновляются данные груза", LeaseExpired:"Истёк срок обработки задания",
  DomesticRouteUnconfirmed:"Маршрут целиком по РФ не подтверждён", UnsupportedProfile:"Параметры машины не поддерживаются",
};
const label = (code: string) => labels[code] ?? code;
type Props = { tripId: string; api: MatchingApi; baseline: MultiLineString; center: Point; tileKey: string };

export function MatchingPanel({ tripId, api, baseline, center, tileKey }: Props) {
  const [job,setJob] = useState<Job>();
  const [items,setItems] = useState<Recommendation[]>([]);
  const [detail,setDetail] = useState<RecommendationDetail>();
  const [cursor,setCursor] = useState<string | null>(null);
  const [error,setError] = useState("");
  const [busy,setBusy] = useState(false);
  const running = job?.state === "Queued" || job?.state === "Running";
  useEffect(() => {
    if (!job) return;
    const controller = new AbortController();
    let timer: ReturnType<typeof setTimeout>;
    const id = job.id;
    async function refresh() {
      try {
        const updated = await api.status(id,controller.signal);
        if (controller.signal.aborted) return;
        setJob(updated);
        if (updated.state === "Queued" || updated.state === "Running") timer = setTimeout(refresh,1000);
        else {
          const page = await api.page(id,undefined,controller.signal);
          if (!controller.signal.aborted) { setItems(page.items); setCursor(page.nextCursor); }
        }
      } catch (e) {
        if (!controller.signal.aborted) {
          setError(label((e as Error).message));
          timer = setTimeout(refresh,3000);
        }
      }
    }
    void refresh();
    return () => { controller.abort(); clearTimeout(timer); };
  },[api,job?.id,running]);

  async function run(action: () => Promise<void>) {
    setBusy(true); setError("");
    try { await action(); } catch (e) { setError(label((e as Error).message)); } finally { setBusy(false); }
  }
  return <section><h3>Подбор груза</h3>
    <button disabled={busy || running} onClick={() => void run(async () => {
      const next = await api.start(tripId); setItems([]); setDetail(undefined); setCursor(null); setJob(next);
    })}>Начать поиск</button>
    {job && <><p role="status">{label(job.state)} · обработано {job.processed} {job.reason && " · " + label(job.reason)}</p>
      {Object.entries(job.rejected).map(([code,n]) => <p key={code}>{label(code)} · {n}</p>)}
      {job.state === "Partial" &&
        !["VariantBudget","PackingBudget","RouteStopLimit","CandidateDeadline","DeadlineWithoutProgress"].includes(job.reason ?? "") &&
        <button disabled={busy} onClick={() => void run(async () =>
        setJob(await api.change(job,"continue")))}>Продолжить</button>}
      {(running || job.state === "Partial") && <button disabled={busy} onClick={() => void run(async () =>
        setJob(await api.change(job,"cancel")))}>Отменить поиск</button>}
      {job.state === "Completed" && !items.length && <p>Подходящих грузов нет.</p>}
    </>}
    {error && <p role="alert">{error}</p>}
    {items.map(item => <article key={item.id}><h4>{item.economics.extraProfit
      ? "Дополнительная прибыль " + item.economics.extraProfit.amount + " ₽" : "Прибыль рассчитана частично"}</h4>
      <p>Выручка {item.revenue.amount} ₽ · известные расходы {item.economics.knownExtraCosts.amount} ₽</p>
      {!!item.economics.missingCosts.length && <p>Нет данных о расходах · {item.economics.missingCosts.map(label).join(", ")}</p>}
      <p>Объезд {Number(item.additionalMeters)/1000} км · дополнительное время {Number(item.totalSeconds)/60} мин,
        из них в движении {Number(item.drivingSeconds)/60} мин</p>
      <p>Укладка проверена. Минимальный остаток {item.minimumKg} кг и {item.minimumM3} м³.</p>
      <p>Действует до {new Date(item.validUntil).toLocaleString("ru-RU")}</p>
      {item.warnings.map(code => <p key={code}>{label(code)}</p>)}
      {job && <button disabled={busy} onClick={() => void run(async () =>
        setDetail(detail?.id === item.id ? undefined : await api.detail(job.id,item.id)))}>Маршрут и расписание</button>}
      {detail?.id === item.id && <>
        <RoutingMap tileKey={tileKey} center={center} baseline={baseline} proposal={detail.route} />
        <ol>{detail.stops.map((s,i) => <li key={i}>{label(s.kind)} · {new Date(s.arrival).toLocaleString("ru-RU",
          {timeZone:s.zone})} – {new Date(s.departure).toLocaleTimeString("ru-RU",{timeZone:s.zone})} ({s.zone})
          <br />Окно {new Date(s.window.start).toLocaleString("ru-RU",{timeZone:s.zone})} –
          {" "}{new Date(s.window.end).toLocaleString("ru-RU",{timeZone:s.zone})}</li>)}</ol>
      </>}</article>)}
    {cursor && job && <button disabled={busy} onClick={() => void run(async () => {
      const page = await api.page(job.id,cursor); setItems(old=>[...old,...page.items]); setCursor(page.nextCursor);
    })}>Ещё рекомендации</button>}
  </section>;
}
