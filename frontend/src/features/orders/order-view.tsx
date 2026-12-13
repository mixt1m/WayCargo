"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useCallback, useEffect, useRef, useState } from "react";
import { ArrowLeft } from "lucide-react";
import { useResource } from "@/api/use-resource";
import { PageHeader } from "@/components/layout/app-shell";
import { Button, Card, ErrorState, Spinner, StatusBadge } from "@/components/ui/primitives";
import { OrderDisputes } from "@/features/disputes/order-disputes";
import { DownloadButton } from "@/features/documents/download-button";
import { DriverRating } from "@/features/reviews/driver-rating";
import { OrderReview } from "@/features/reviews/order-review";
import { OrderPosition } from "@/features/tracking/order-position";
import { formatDecimal, formatRubles, formatWindow } from "@/lib/format";
import { timeZoneLabel } from "@/lib/time-zones";
import { OrderActions } from "./order-actions";
import { loadOrder, loadOrderView, OtherSideError, type LoadedOrder } from "./order-api";
import { isOpen, orderStates, orderTitle, type OrderLoad, type Side } from "./order-model";
import { OrderTimeline } from "./order-timeline";

const CONTACT_CHECK_MS = 15_000;

export function OrderPage({ id, side }: { id: string; side: Side }) {
  const router = useRouter();
  const [refreshing, setRefreshing] = useState(false);
  const contactCheck = useRef<AbortController>(null);
  const { data, failure, reload, replace } = useResource(useCallback((signal: AbortSignal) => loadOrder(id, side, signal).catch((error: unknown) => {
    if (!(error instanceof OtherSideError)) throw error;
    if (!signal.aborted) router.replace(`/${error.side}/orders/${id}`);
    // The spinner stays until the other page opens.
    return new Promise<never>(() => undefined);
  }), [id, side, router]));
  useEffect(() => {
    if (!data || !isOpen(data.view) || refreshing) return;
    const controller = new AbortController();
    contactCheck.current = controller;
    const { signal } = controller;
    let pending = false;
    const check = async () => {
      if (pending || signal.aborted || document.hidden) return;
      pending = true;
      try {
        const next = await loadOrderView(id, side, AbortSignal.any([signal, AbortSignal.timeout(CONTACT_CHECK_MS)]));
        if (signal.aborted) return;
        if (next.etag !== data.etag || next.view.order.state !== data.view.order.state) reload();
        else replace({ ...data, ...next });
      } catch {
        if (!signal.aborted) reload();
      }
    };
    const timer = setTimeout(() => void check(), CONTACT_CHECK_MS);
    document.addEventListener("visibilitychange", check, { signal });
    return () => {
      controller.abort();
      clearTimeout(timer);
    };
  }, [data, id, reload, replace, refreshing, side]);

  const back = <Link className="back-link" href={`/${side}/orders`}><ArrowLeft size={16} aria-hidden />Заказы</Link>;
  if (failure) return <>{back}<Card><ErrorState title="Заказ не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card></>;
  if (!data) return <>{back}<Card className="panel"><Spinner /></Card></>;

  // The answer to a command has no history or trip, so the whole page is read again.
  const refresh = async () => {
    contactCheck.current?.abort();
    setRefreshing(true);
    try {
      replace(await loadOrder(id, side));
    } catch {
      reload();
    } finally {
      setRefreshing(false);
    }
  };
  return <>{back}<OrderDetails loaded={data} side={side} refresh={refresh} refreshing={refreshing} /></>;
}

function OrderDetails({ loaded, side, refresh, refreshing }: {
  loaded: LoadedOrder; side: Side; refresh: () => Promise<void>; refreshing: boolean;
}) {
  const { view, load, history } = loaded;
  const { order, price, evidenceId, hasOpenDispute, contact } = view;
  const { label, tone } = orderStates[order.state];
  return <>
    <PageHeader title={orderTitle(view)} />
    <div className="cargo-layout">
      <div className="stack">
        <OrderActions loaded={loaded} side={side} refresh={refresh} />
        {side === "shipper" && order.state === "Closed" && <OrderReview orderId={order.id} />}
        {order.state !== "Confirmed" && order.state !== "Cancelled" && <OrderDisputes view={view} etag={loaded.etag} side={side} refresh={refresh} />}
        {side === "shipper" && load && isOpen(view) &&
          <OrderPosition orderId={order.id} confirmed={order.state === "Confirmed"} pickup={load.pickup.point} delivery={load.delivery.point} />}
        {load && <Card className="panel"><h2>Маршрут груза</h2><ol className="timeline">
          <Stop title="Погрузка" stop={load.pickup} /><Stop title="Выгрузка" stop={load.delivery} />
        </ol></Card>}
        <OrderTimeline history={history} />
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
            </>
            : <>
              <div><dt>Груз</dt><dd><Link href={`/shipper/cargo/${order.cargoId}`}>Открыть</Link></dd></div>
              <div><dt>Рейтинг</dt><dd><DriverRating driverId={order.driverId} /></dd></div>
            </>}
          {!refreshing && contact && <>
            <div><dt>{side === "carrier" ? "Отправитель" : "Перевозчик"}</dt><dd className="order-contact-value">{contact.displayName}</dd></div>
            {isOpen(view) && <>
              <div><dt>Телефон</dt><dd>{contact.phone ? <a href={`tel:${contact.phone.replace(/[^+\d]/g, "")}`}>{contact.phone}</a> : "не указан"}</dd></div>
              <div><dt>Email</dt><dd className="order-contact-value">{contact.email
                ? <a href={`mailto:${encodeURIComponent(contact.email).replace("%40", "@")}`}>{contact.email}</a> : "не указан"}</dd></div>
            </>}
          </>}
        </dl>
        {hasOpenDispute && <p className="notice tone-warning">По заказу открыт спор. Пока его не решит администратор, заказ не закроется.</p>}
        {evidenceId && <DownloadButton id={evidenceId} label="Подтверждение доставки" className="matching-link" />}
      </Card>
    </div>
  </>;
}

function Stop({ title, stop }: { title: string; stop: OrderLoad["pickup"] }) {
  return <li><small>{title}</small><strong>{stop.address}</strong>
    <p>{formatWindow(stop.window, stop.zone)} <span className="muted">· {timeZoneLabel(stop.zone)}</span></p></li>;
}
