"use client";

import { memo, useCallback, useEffect, useMemo, useState, type ReactNode } from "react";
import { ArrowRight, Search } from "lucide-react";
import { HttpError, type CursorPage } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { RouteMap } from "@/components/map/route-map";
import { Button, Card, EmptyState, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { ApplyCard } from "@/features/applications/apply-card";
import { loadTrip, tripFailure } from "@/features/trips/trip-api";
import { stopKinds, type Trip } from "@/features/trips/trip-model";
import { formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { timeZoneLabel } from "@/lib/time-zones";
import { changeJob, loadJob, loadManualRecommendation, loadPublishedDetails, loadRecommendation, loadRecommendations, startJob } from "./matching-api";
import {
  delay, detour, foundCount, isRunning, jobStates, manualReasons, matchStops, missingCosts, reasonText, rejectionList, routeLines, warningList,
  type Job, type Recommendation, type RecommendationDetail,
} from "./matching-model";
import { useCargo } from "./use-cargo";
import { PublishedCargoContent } from "./published-cargo-details";

const POLL_MS = 2000;
const RETRY_MS = 5000;

// Keep checking completed and partial jobs while their results are open.
function useJob(id: string | undefined) {
  const [state, setState] = useState<{ id: string; job: Job; page: CursorPage<Recommendation> }>();
  const [failure, setFailure] = useState<{ id: string; text: string }>();
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    if (!id) return;
    const controller = new AbortController();
    const { signal } = controller;
    let timer: ReturnType<typeof setTimeout>;
    let seen: string | undefined;
    const poll = async () => {
      try {
        const { job } = await loadJob(id, signal);
        const revision = `${job.state}/${job.processed}`;
        const stale = job.reason === "StaleVersion";
        const page = stale ? { items: [], nextCursor: null }
          : revision !== seen ? await loadRecommendations(id, undefined, signal) : undefined;
        if (signal.aborted) return;
        seen = revision;
        setState(previous => ({ id, job, page: page ?? (previous?.id === id ? previous.page : { items: [], nextCursor: null }) }));
        setFailure(undefined);
        if (!stale && (job.state !== "Cancelled" || foundCount(job) > 0)) {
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
  }, [id, attempt]);

  const current = state?.id === id ? state : undefined;
  return {
    job: current?.job, page: current?.page,
    failure: failure?.id === id ? failure?.text : undefined,
    refresh: useCallback(() => setAttempt(value => value + 1), []),
    append: (next: CursorPage<Recommendation>) => setState(previous => previous && previous.id === id
        && previous.job.reason !== "StaleVersion"
        ? { ...previous, page: { items: [...previous.page.items, ...next.items], nextCursor: next.nextCursor } } : previous),
  };
}

export function TripSearch({ tripId, jobId, onStart, children }: {
  tripId: string; jobId?: string; onStart: (jobId: string) => void; children: ReactNode;
}) {
  const { data: loaded } = useResource(useCallback((signal: AbortSignal) => loadTrip(tripId, signal), [tripId]), 15_000);
  const { job, page, failure: jobFailure, refresh, append } = useJob(jobId);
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
      {job && <JobStatus job={job} busy={busy} onChange={action => void change(action)} />}
    </Card>
    {!jobFailure && job && page && (page.items.length > 0 && current
      ? <div className="matching-layout">
        <div>
          <ul className="offers" aria-label="Подходящие грузы">{page.items.map(item => <li key={item.id}>
            <Offer offer={item} pressed={item === current} onSelect={() => setSelected(item.id)} /></li>)}</ul>
          {page.nextCursor && !running && <Button variant="secondary" loading={busy}
            onClick={() => void run(async () => append(await loadRecommendations(job.id, page.nextCursor!)))}>Показать ещё</Button>}
        </div>
        <RecommendationDetails key={current.id} jobId={job.id} id={current.id} trip={loaded?.trip} applied={applied} onApplied={setApplied} />
      </div>
      : !running && <Card>{job.reason === "StaleVersion" || foundCount(job) > 0
        ? <EmptyState title="Результаты устарели"><p>Рейс или машина изменились после поиска. Начните новый.</p></EmptyState>
        : job.state !== "Completed" ? <EmptyState title="Пока ничего не нашлось"><p>Проверены не все грузы.</p></EmptyState>
        : <EmptyState title="Подходящих грузов нет"><p>Попробуйте позже или проверьте параметры подбора в рейсе.</p></EmptyState>}</Card>)}
  </div>;
}

function JobStatus({ job, busy, onChange }: { job: Job; busy: boolean; onChange: (action: "continue" | "cancel") => void }) {
  const { label, tone } = jobStates[job.state];
  const rejected = rejectionList(job);
  return <div>
    <div className="search-status">
      <StatusBadge tone={tone}>{label}</StatusBadge>
      <p role="status">Проверено грузов: {job.processed}, подошло: {foundCount(job)}.{job.reason && ` ${reasonText(job.reason)}`}</p>
      {job.state === "Partial" && <Button disabled={busy} onClick={() => onChange("continue")}>Продолжить</Button>}
      {isRunning(job) && <Button variant="secondary" disabled={busy} onClick={() => onChange("cancel")}>Остановить</Button>}
    </div>
    {rejected.length > 0 && <details className="more">
      <summary>Почему не подошли</summary>
      <ul className="rejections">{rejected.map(({ text, count }, index) => <li key={index}>{text}: {count}</li>)}</ul>
    </details>}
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
  return <div className="stack">
    <ApplyCard recommendationId={id} price={data.revenue} applied={applied} onApplied={onApplied}
      onOutdated={() => setOutdated("StaleVersion")} />
    <Card className="panel"><h2>Подробности груза</h2><PublishedCargoContent data={cargo} /></Card>
    <Card className="panel"><h2>Как изменится маршрут</h2>
      {data.route && data.baselineRoute ? <RouteComparison detail={data} />
        : <p>Для этого расчёта сравнение на карте недоступно. Запустите новый поиск, чтобы увидеть оба маршрута.</p>}
      {notes.length > 0 && <ul className="route-notes">{notes.map(note => <li key={note}>{note}</li>)}</ul>}
    </Card>
    <Card className="panel"><h2>Деньги и место</h2><dl className="details">
      <div><dt>Заплатит отправитель</dt><dd>{formatRubles(data.revenue)}</dd></div>
      <div><dt>{economics.extraProfit ? "Расходы на крюк" : "Известные расходы на крюк"}</dt><dd>{formatRubles(economics.knownExtraCosts)}</dd></div>
      {economics.extraProfit && <div><dt>Останется</dt><dd>{formatRubles(economics.extraProfit)}</dd></div>}
      <div><dt>Крюк и время</dt><dd>{detour(data.additionalMeters)}, {delay(data.totalSeconds)}</dd></div>
      <div><dt>Останется свободно</dt><dd>{formatDecimal(data.minimumKg)} кг, {formatDecimal(Number(data.minimumM3).toFixed(1))} м³</dd></div>
      <div><dt>Расчёт действует до</dt><dd>{formatDateTime(data.validUntil, end.zone)}</dd></div>
    </dl>
      {economics.missingCosts.length > 0 && <p className="muted text-small map-note">Не учтено: {missingCosts(economics.missingCosts)}. Расходы на топливо и время задаются в рейсе.</p>}
    </Card>
    {trip?.version === data.tripVersion && <Card className="panel"><h2>Расписание с грузом</h2>
      <Schedule stops={matchStops(data.stops, trip.plan)} cargoId={data.cargoId} />
    </Card>}
  </div>;
}

const RouteComparison = memo(function RouteComparison({ detail }: { detail: RecommendationDetail }) {
  const baseline = useMemo(() => detail.baselineRoute ? routeLines(detail.baselineRoute) : undefined, [detail.baselineRoute]);
  const proposal = useMemo(() => detail.route ? routeLines(detail.route) : undefined, [detail.route]);
  return <>
    <RouteMap label="Карта сравнения маршрутов" stops={detail.baselineStops} lines={baseline}
      proposal={proposal} cargoStops={detail.cargoStops} />
    <ul className="legend" aria-label="Обозначения на карте">
      <li><span className="legend-baseline" />Исходный маршрут</li>
      <li><span className="legend-proposal" />Предварительный маршрут</li>
      <li><span className="legend-stop" aria-hidden>1</span>Исходные остановки</li>
      <li><span className="legend-cargo" aria-hidden>П</span>Новая погрузка</li>
      <li><span className="legend-cargo" aria-hidden>В</span>Новая выгрузка</li>
    </ul>
  </>;
// An authorized refresh of the same recommendation returns its immutable route comparison.
}, (previous, next) => previous.detail.id === next.detail.id);

function Schedule({ stops, cargoId }: { stops: ReturnType<typeof matchStops>; cargoId: string }) {
  const cargo = useCargo(cargoId).data;
  return <ol className="timeline">{stops.map(({ estimate, planned }, index) => {
    const { kind, zone, arrival, departure, window } = estimate;
    return <li key={index} className={planned ? undefined : "added"}>
      <small>{stopKinds[kind]}{!planned && " нового груза"}</small>
      <strong>{planned?.visit.place.displayAddress ?? (kind === "Pickup" ? cargo?.pickup : cargo?.delivery)?.locality ?? "Место недоступно"}</strong>
      <p>{arrival === departure ? formatDateTime(arrival, zone) : formatWindow({ start: arrival, end: departure }, zone)} <span className="muted">· {timeZoneLabel(zone)}</span></p>
      {!planned && <p className="muted text-small">Отправитель ждёт {formatWindow(window, zone)}</p>}
    </li>;
  })}</ol>;
}
