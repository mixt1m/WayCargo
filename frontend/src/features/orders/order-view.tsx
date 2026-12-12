"use client";

import Link from "next/link";
import { useCallback, useState } from "react";
import { ArrowLeft, FileText } from "lucide-react";
import { errorMessage } from "@/api/errors";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { Button, Card, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { DriverRating } from "@/features/applications/driver-rating";
import { documentLink } from "@/features/documents/document-api";
import { OrderPosition } from "@/features/tracking/order-position";
import { formatDateTime, formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { defaultTimeZone, timeZoneLabel } from "@/lib/time-zones";
import { OrderActions } from "./order-actions";
import { loadOrder, type LoadedOrder } from "./order-api";
import { isOpen, orderStates, orderSteps, orderTitle, type OrderLoad, type Side } from "./order-model";

export function OrderPage({ id, side }: { id: string; side: Side }) {
  const { data, failure, reload, replace } = useResource(useCallback((signal: AbortSignal) => loadOrder(id, side, signal), [id, side]));
  const back = <Link className="back-link" href={`/${side}/orders`}><ArrowLeft size={16} aria-hidden />Заказы</Link>;
  if (failure) return <>{back}<Card><ErrorState title="Заказ не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card></>;
  if (!data) return <>{back}<Card className="panel"><Spinner /></Card></>;

  // The answer to a command has no history or trip, so the whole page is read again.
  const refresh = async () => {
    try {
      replace(await loadOrder(id, side));
    } catch {
      reload();
    }
  };
  return <>{back}<OrderDetails loaded={data} side={side} refresh={refresh} /></>;
}

function OrderDetails({ loaded, side, refresh }: { loaded: LoadedOrder; side: Side; refresh: () => Promise<void> }) {
  const { view, load, history } = loaded;
  const { order, price, evidenceId, hasOpenDispute, contact } = view;
  const { label, tone } = orderStates[order.state];
  return <>
    <PageHeader title={orderTitle(view)} />
    <div className="cargo-layout">
      <div className="stack">
        <OrderActions loaded={loaded} side={side} refresh={refresh} />
        {side === "shipper" && load && isOpen(view) &&
          <OrderPosition orderId={order.id} confirmed={order.state === "Confirmed"} pickup={load.pickup.point} delivery={load.delivery.point} />}
        {load && <Card className="panel"><h2>Маршрут груза</h2><ol className="timeline">
          <Stop title="Погрузка" stop={load.pickup} /><Stop title="Выгрузка" stop={load.delivery} />
        </ol></Card>}
        <Card className="panel"><h2>Ход заказа</h2><ol className="timeline">{orderSteps(history).map((step, index) =>
          <li key={index} className={step.at ? "done" : undefined} aria-current={index === history.length - 1 ? "step" : undefined}>
            <strong>{step.label}</strong>
            {step.at ? <p>{formatDateTime(step.at, defaultTimeZone)} МСК</p> : <p className="muted">Впереди</p>}
            {step.note && <p className="description">{step.note}</p>}
          </li>)}</ol></Card>
      </div>
      <Card className="panel summary">
        <StatusBadge tone={tone}>{label}</StatusBadge>
        <p className="price">{formatRubles(price)}</p>
        <dl className="details">
          {load && <>
            <div><dt>Мест</dt><dd>{load.pieceCount}</dd></div>
            <div><dt>Вес</dt><dd>{formatDecimal(load.totalMassKg)} кг</dd></div>
            <div><dt>Объём</dt><dd>{formatDecimal(load.totalVolumeM3)} м³</dd></div>
          </>}
          {side === "carrier"
            ? <>
              <div><dt>Рейс</dt><dd><Link href={`/carrier/trips/${order.tripId}`}>Открыть</Link></dd></div>
              <div><dt>Отправитель</dt><dd>{contact?.displayName ?? "—"}</dd></div>
            </>
            : <>
              <div><dt>Груз</dt><dd><Link href={`/shipper/cargo/${order.cargoId}`}>Открыть</Link></dd></div>
              <div><dt>Перевозчик</dt><dd>{contact?.displayName ?? "—"}</dd></div>
              <div><dt>Рейтинг</dt><dd><DriverRating driverId={order.driverId} /></dd></div>
            </>}
          {isOpen(view) && <div><dt>Телефон</dt><dd>{contact?.phone ? <a href={`tel:${contact.phone.replace(/[^+\d]/g, "")}`}>{contact.phone}</a> : "не указан"}</dd></div>}
        </dl>
        {hasOpenDispute && <p className="notice tone-warning">По заказу открыт спор. Пока его не решит администратор, заказ не закроется.</p>}
        {evidenceId && <Evidence id={evidenceId} />}
      </Card>
    </div>
  </>;
}

function Stop({ title, stop }: { title: string; stop: OrderLoad["pickup"] }) {
  return <li><small>{title}</small><strong>{stop.address}</strong>
    <p>{formatWindow(stop.window, stop.zone)} <span className="muted">· {timeZoneLabel(stop.zone)}</span></p></li>;
}

function Evidence({ id }: { id: string }) {
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  async function open() {
    setBusy(true);
    setFailure(undefined);
    try {
      // The storage answers with an attachment, so the browser saves the file and stays on the page.
      window.location.assign(await documentLink(id));
    } catch (error) {
      setFailure(errorMessage(error));
    }
    setBusy(false);
  }
  return <>
    <Button variant="secondary" className="matching-link" loading={busy} onClick={() => void open()}><FileText size={16} aria-hidden />Подтверждение доставки</Button>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
  </>;
}
