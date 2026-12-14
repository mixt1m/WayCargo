"use client";

import { memo, useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { ArrowRight, Search } from "lucide-react";
import { HttpError } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { RouteMap } from "@/components/map/route-map";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { ApplyCard } from "@/features/applications/apply-card";
import { loadTrip, tripFailure } from "@/features/trips/trip-api";
import { originalFinishLabel, stopKinds, type Trip } from "@/features/trips/trip-model";
import { formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { timeZoneLabel } from "@/lib/time-zones";
import { changeJob, loadJob, loadManualRecommendation, loadPublishedDetails, loadRecommendation, loadRecommendations, startJob } from "./matching-api";
import {
  delay, detour, isRunning, jobStates, manualReasons, matchStops, missingCosts, reasonText, routeLines, warningList,
  type Job, type Recommendation, type RecommendationDetail,
} from "./matching-model";
import { useCargo } from "./use-cargo";
import { PublishedCargoContent } from "./published-cargo-details";

const POLL_MS = 2000;
const RETRY_MS = 5000;

type RecommendationsPage = Awaited<ReturnType<typeof loadRecommendations>>;

// Publication and recommendation expiry can change visible results without changing the job version.
function useJob(id: string | undefined, cursor?: string) {
  const [state, setState] = useState<{ id: string; cursor?: string; job: Job; page: RecommendationsPage }>();
  const [failure, setFailure] = useState<{ id: string; text: string }>();
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!id) return;
    const controller = new AbortController();
    const { signal } = controller;
    let timer: ReturnType<typeof setTimeout>;
    const poll = async () => {
      try {
        const { job } = await loadJob(id, signal);
        const stale = job.reason === "StaleVersion";
        const page = stale ? { items: [], nextCursor: null, totalCount: 0 }
          : await loadRecommendations(id, cursor, signal);
        if (signal.aborted) return;
        setState({ id, cursor, job, page });
        setFailure(undefined);
        if (!stale) {
          timer = setTimeout(() => void poll(), isRunning(job) ? POLL_MS : RETRY_MS);
        }
      } catch (error) {
        if (signal.aborted) return;
        setFailure({ id, text: errorMessage(error) });
        const gone = error instanceof HttpError && error.status < 500 && error.status !== 429;
        if (!gone) timer = setTimeout(() => void poll(), RETRY_MS);
      }
    };
    void poll();
    return () => { controller.abort(); clearTimeout(timer); };
  }, [id, cursor, attempt]);

  const current = state?.id === id ? state : undefined;
  return {
    job: current?.job, totalCount: current?.page.totalCount,
    page: current?.cursor === cursor ? current?.page : undefined,
    failure: failure?.id === id ? failure?.text : undefined,
    refresh: useCallback(() => setAttempt(value => value + 1), []),
  };
}

export function TripSearch({ tripId, jobId, onStart, children }: {
  tripId: string; jobId?: string; onStart: (jobId: string) => void; children: ReactNode;
}) {
  const { data: loaded } = useResource(useCallback((signal: AbortSignal) => loadTrip(tripId, signal), [tripId]), 15_000);
  const [pagination, setPagination] = useState<{ jobId?: string; cursors: string[] }>();
  const cursors = (pagination?.jobId === jobId && pagination?.cursors) || [];
  const { job, page, totalCount, failure: jobFailure, refresh } = useJob(jobId, cursors.at(-1));
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  const [selected, setSelected] = useState<string>();
  const [applied, setApplied] = useState<string>();
  const running = !!job && isRunning(job);
  const current = page?.items.find(item => item.id === selected) ?? page?.items[0];

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setFailure(undefined);
    try {
      await action();
    } catch (error) {
      if (error instanceof HttpError && (error.problem?.code === "StaleVersion" || error.problem?.code === "PreconditionFailed")) refresh();
      setFailure(tripFailure(error, {
        StateConflict: "Подбор сейчас недоступен. Рейс должен быть запланирован или в пути, а машина — включена.",
        StaleVersion: "Рейс или машина изменились. Начните новый поиск.",
      }));
    }
    setBusy(false);
  }
  // A new search needs a new key, a repeated request after a lost answer keeps the old one.
  const start = () => run(async () => onStart((await startJob(tripId, commandKey({ tripId, after: jobId }))).id));
  const change = (action: "continue" | "cancel") => run(async () => {
    await changeJob(jobId!, action, commandKey);
    refresh();
  });

  return <div className="stack">
    <Card className="panel form">
      <div className="search-bar">{children}
        <Button loading={busy} disabled={running} onClick={() => void start()}><Search size={16} aria-hidden />{job ? "Искать заново" : "Найти грузы"}</Button>
      </div>
      {(failure ?? jobFailure) && <p className="notice tone-danger" role="alert">{failure ?? jobFailure}</p>}
      {job && !jobFailure && <JobStatus job={job} totalCount={totalCount ?? 0} busy={busy} onChange={action => void change(action)} />}
      {jobFailure && <Button variant="secondary" onClick={refresh}>Обновить состояние поиска</Button>}
    </Card>
    {!jobFailure && jobId && !page && <Card className="panel"><Spinner /></Card>}
    {!jobFailure && job && page && <>
      {page.items.length > 0 && current
      ? <div className="matching-layout">
        <div>
          <ul className="offers" aria-label="Подходящие грузы">{page.items.map(item => <li key={item.id}>
            <Offer offer={item} pressed={item === current} onSelect={() => setSelected(item.id)} /></li>)}</ul>
        </div>
        <RecommendationDetails key={current.id} jobId={job.id} id={current.id} trip={loaded?.trip} applied={applied} onApplied={setApplied} />
      </div>
      : !running && (job.reason === "StaleVersion" || job.state === "Partial" || job.state === "Completed" || page.totalCount > 0) && <Card>{job.reason === "StaleVersion"
        ? <EmptyState title="Результаты устарели"><p>Рейс или машина изменились после поиска. Начните новый.</p></EmptyState>
        : job.state === "Partial" && page.totalCount === 0
          ? <EmptyState title="Пока ничего не нашлось"><p>{job.reason === "VariantBudget"
            ? "В пределах лимита проверок допустимый план не найден."
            : "Продолжите поиск, чтобы проверить остальные грузы."}</p></EmptyState>
          : job.state === "Completed" && page.totalCount === 0
            ? <EmptyState title="Подходящих грузов нет"><p>Проверьте параметры подбора в рейсе и запустите поиск снова.</p></EmptyState>
            : <EmptyState title="На этой странице нет актуальных предложений" />}</Card>}
      {job.reason !== "StaleVersion" && (cursors.length > 0 || page.nextCursor) && <CursorPagination
        onPrevious={cursors.length ? () => setPagination({ jobId, cursors: cursors.slice(0, -1) }) : undefined}
        onNext={page.nextCursor ? () => setPagination({ jobId, cursors: [...cursors, page.nextCursor!] }) : undefined} />}
    </>}
  </div>;
}

function JobStatus({ job, totalCount, busy, onChange }: {
  job: Job; totalCount: number; busy: boolean; onChange: (action: "continue" | "cancel") => void;
}) {
  const stale = job.reason === "StaleVersion";
  const { label, tone } = stale ? { label: "Поиск устарел", tone: "warning" as const } : jobStates[job.state];
  return <div className="search-status">
    <StatusBadge tone={tone}>{label}</StatusBadge>
    <p role="status">{job.state === "Partial" || isRunning(job) ? "Подходящих грузов пока" : "Подходящих грузов"}: {totalCount}.
      {job.reason && ` ${reasonText(job.reason, job.state)}`}</p>
    {!stale && job.state === "Partial" && job.reason !== "VariantBudget" &&
      <Button disabled={busy} onClick={() => onChange("continue")}>Продолжить</Button>}
    {!stale && isRunning(job) && <Button variant="secondary" disabled={busy} onClick={() => onChange("cancel")}>Остановить</Button>}
  </div>;
}

function Offer({ offer, pressed, onSelect }: { offer: Recommendation; pressed: boolean; onSelect: () => void }) {
  const { data: cargo, failure } = useCargo(offer.cargoId);
  const { extraProfit } = offer.economics;
  return <button type="button" className="offer" aria-pressed={pressed} onClick={onSelect}>
    <span className="row-between"><span className="offer-title">{cargo?.title ?? (failure ? "Груз больше не опубликован" : "Груз")}</span>
      <span className="offer-price">{formatRubles(offer.revenue)}</span></span>
    {cargo && <span>{cargo.pickup.locality}<ArrowRight size={14} aria-label="—" />{cargo.delivery.locality} · {formatDecimal(cargo.totalMassKg)} кг, {formatDecimal(cargo.totalVolumeM3)} м³</span>}
    <span className="muted">{detour(offer.additionalMeters)}, {delay(offer.totalSeconds)}</span>
    <span>{extraProfit ? <>Останется после расходов <strong>{formatRubles(extraProfit)}</strong></> : <span className="muted">Расходы посчитаны не полностью</span>}</span>
  </button>;
}

export function RecommendationDetails({ jobId, id, trip, applied, onApplied }: {
  jobId?: string; id: string; trip?: Trip; applied?: string; onApplied: (id: string) => void;
}) {
  const { data: result, failure, reload } = useResource(useCallback(async (signal: AbortSignal) => {
    const automatic = jobId ? await loadRecommendation(jobId, id, signal) : undefined;
    try {
      const detail = jobId ? automatic : await loadManualRecommendation(id, signal);
      if (!detail) return null;
      const cargo = await loadPublishedDetails(detail.cargoId, signal);
      return cargo.cargo.version === detail.cargoVersion ? { detail, cargo } : null;
    } catch (error) {
      if (error instanceof HttpError && [403, 404, 409].includes(error.status)) {
        const code = errorCode(error) ?? "";
        return jobId ? null : { unavailable: manualReasons[code] ?? manualReasons.StaleVersion };
      }
      throw error;
    }
  }, [jobId, id]), 15_000);
  const current = result && "detail" in result ? result : undefined;
  const validUntil = current?.detail?.validUntil;
  const [outdated, setOutdated] = useState<"Expired" | "StaleVersion">();
  useEffect(() => {
    if (!validUntil) return;
    const timer = setTimeout(() => setOutdated("Expired"), Math.max(0, Date.parse(validUntil) - Date.now()));
    return () => clearTimeout(timer);
  }, [validUntil]);
  const tripChanged = current?.detail && trip && BigInt(trip.version) > BigInt(current.detail.tripVersion);
  if (failure) return <Card><ErrorState title="Расчёт не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (result === null || result?.unavailable || outdated || tripChanged) return <Card><EmptyState title="Рекомендация недоступна">
    <p>{result?.unavailable ?? (jobId ? "Данные подбора изменились или срок расчёта истёк. Начните новый поиск."
      : manualReasons[outdated ?? "StaleVersion"])}</p>
  </EmptyState></Card>;
  if (!current?.detail) return <Card className="panel"><Spinner /></Card>;

  const { detail: data, cargo } = current;
  const { economics } = data;
  const end = data.stops.at(-1)!;
  const notes = warningList(data.warnings);
  const changedFinish = data.finishChange?.proposed;
  return <div className="stack">
    <ApplyCard input={{ recommendationId: id }} price={data.revenue} applied={applied} onApplied={onApplied}
      onOutdated={() => setOutdated("StaleVersion")} finish={data.finishChange ? {
        previous: data.finishChange.previous.displayAddress, proposed: data.finishChange.proposed.displayAddress,
      } : undefined} />
    <Card className="panel"><h2>Подробности груза</h2><PublishedCargoContent data={cargo} /></Card>
    <Card className="panel"><h2>Как изменится маршрут</h2>
      {data.searchIncomplete && <p className="muted">Показан проверенный вариант. Часть вариантов не проверена в пределах лимита расчёта.</p>}
      {data.route && data.baselineRoute ? <RouteComparison detail={data} />
        : <p>Для этого расчёта сравнение на карте недоступно. Запустите новый поиск, чтобы увидеть оба маршрута.</p>}
      {notes.length > 0 && <ul className="route-notes">{notes.map(note => <li key={note}>{note}</li>)}</ul>}
    </Card>
    <Card className="panel"><h2>Деньги и место</h2><dl className="details">
      <div><dt>Заплатит отправитель</dt><dd>{formatRubles(data.revenue)}</dd></div>
      <div><dt>{economics.extraProfit ? "Изменение расходов" : "Известное изменение расходов"}</dt><dd>{formatRubles(economics.knownExtraCosts)}</dd></div>
      {economics.extraProfit && <div><dt>Останется</dt><dd>{formatRubles(economics.extraProfit)}</dd></div>}
      <div><dt>Изменение пробега и времени</dt><dd>{detour(data.additionalMeters)}, {delay(data.totalSeconds)} до финиша</dd></div>
      {changedFinish && <div><dt>Изменение времени за рулём</dt><dd>{delay(data.drivingSeconds)}</dd></div>}
      <div><dt>Останется свободно</dt><dd>{formatDecimal(data.minimumKg)} кг, {formatDecimal(Number(data.minimumM3).toFixed(1))} м³</dd></div>
      <div><dt>Расчёт действует до</dt><dd>{formatDateTime(data.validUntil, end.zone)}</dd></div>
    </dl>
      {economics.missingCosts.length > 0 && <p className="muted text-small map-note">Не учтено: {missingCosts(economics.missingCosts)}. Расходы на топливо и время задаются в рейсе.</p>}
    </Card>
    {trip?.version === data.tripVersion && <Card className="panel"><h2>Расписание с грузом</h2>
      <Schedule stops={matchStops(data.stops, trip.plan)} cargoId={data.cargoId}
        finishAddress={changedFinish?.displayAddress} trip={trip} />
    </Card>}
    {changedFinish && trip?.version !== data.tripVersion && <Card className="panel"><h2>Предлагаемый финиш</h2>
      <p>{changedFinish.displayAddress} · {formatDateTime(end.departure, end.zone)}</p></Card>}
  </div>;
}

const RouteComparison = memo(function RouteComparison({ detail }: { detail: RecommendationDetail }) {
  const baseline = useMemo(() => detail.baselineRoute ? routeLines(detail.baselineRoute) : undefined, [detail.baselineRoute]);
  const proposal = useMemo(() => detail.route ? routeLines(detail.route) : undefined, [detail.route]);
  const finish = detail.finishChange?.proposed.location;
  return <>
    <RouteMap label="Карта сравнения маршрутов" stops={detail.baselineStops} lines={baseline}
      proposal={proposal} cargoStops={detail.cargoStops} proposedFinish={finish} />
    <ul className="legend" aria-label="Обозначения на карте">
      <li><span className="legend-baseline" />Исходный маршрут</li>
      <li><span className="legend-proposal" />Предварительный маршрут</li>
      <li><span className="legend-stop" aria-hidden>1</span>Исходные остановки</li>
      <li><span className="legend-cargo" aria-hidden>П</span>Новая погрузка</li>
      <li><span className="legend-cargo" aria-hidden>В</span>Новая выгрузка</li>
      {finish && <li><span className="legend-cargo" aria-hidden>Ф</span>Предлагаемый финиш</li>}
    </ul>
  </>;
// An authorized refresh of the same recommendation returns its immutable route comparison.
}, (previous, next) => previous.detail.id === next.detail.id);

function Schedule({ stops, cargoId, finishAddress, trip }: {
  stops: ReturnType<typeof matchStops>; cargoId: string; finishAddress?: string; trip: Trip;
}) {
  const cargo = useCargo(cargoId).data;
  return <ol className="timeline">{stops.map(({ estimate, planned }, index) => {
    const { kind, stopId, zone, arrival, departure, window } = estimate;
    const changedEnd = kind === "End" && finishAddress;
    const original = kind === "Waypoint" && stopId === trip.id;
    const newCargo = !planned && (kind === "Pickup" || kind === "Delivery");
    const address = original ? trip.input.stops.at(-1)?.visit.place.displayAddress
      : (kind === "Pickup" ? cargo?.pickup : cargo?.delivery)?.locality;
    return <li key={index} className={planned && !changedEnd ? undefined : "added"}>
      <small>{changedEnd ? "Предлагаемый финиш" : original ? originalFinishLabel : stopKinds[kind]}{newCargo && " нового груза"}</small>
      <strong>{changedEnd || planned?.visit.place.displayAddress || address || "Место недоступно"}</strong>
      <p>{arrival === departure ? formatDateTime(arrival, zone) : formatWindow({ start: arrival, end: departure }, zone)} <span className="muted">· {timeZoneLabel(zone)}</span></p>
      {newCargo && <p className="muted text-small">Отправитель ждёт {formatWindow(window, zone)}</p>}
    </li>;
  })}</ol>;
}
