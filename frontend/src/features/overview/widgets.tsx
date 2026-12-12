"use client";

import Link from "next/link";
import type { ReactNode } from "react";
import { ArrowRight, Bell } from "lucide-react";
import { useResource } from "@/api/use-resource";
import type { Workspace } from "@/components/layout/navigation";
import { Button, Card, Spinner, StatCard, StatusBadge, Table } from "@/components/ui/primitives";
import { loadNotifications, markRead } from "@/features/notifications/notification-api";
import { notificationHref, notificationTitle } from "@/features/notifications/notification-model";
import { orderStates, orderTitle, type Order } from "@/features/orders/order-model";
import { formatDateTime, formatRubles } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { useSession } from "@/session/use-session";

export const ROWS = 5;
export const moscowTime = (isoUtc: string) => `${formatDateTime(isoUtc, defaultTimeZone)} МСК`;

// Every part of the page loads on its own, so one failure leaves the others readable.
export type Source<T> = { data?: T; failure?: string; reload: () => void };

export function Greeting() {
  const session = useSession();
  return session.status === "ready" && <p className="muted greeting">Здравствуйте, {session.profile.displayName}!</p>;
}

export function Stat<T>({ source, label, href, value, note, icon, tone }: {
  source: Source<T>; label: string; href: string; value: (data: T) => ReactNode; note: (data: T) => string;
  icon: ReactNode; tone?: Parameters<typeof StatCard>[0]["tone"];
}) {
  const { data, failure } = source;
  return <StatCard label={<Link className="card-link" href={href}>{label}</Link>} icon={icon} tone={tone}
    value={data === undefined ? "—" : value(data)} note={data !== undefined ? note(data) : failure ? "Не загрузилось" : "Загрузка…"} />;
}

export function Panel<T>({ source, title, href, linkLabel, empty, isEmpty, className = "", children }: {
  className?: string; source: Source<T>; title: string; href: string; linkLabel: string; empty: string; isEmpty: (data: T) => boolean; children: (data: T) => ReactNode;
}) {
  const { data, failure, reload } = source;
  return <Card className={`panel ${className}`}>
    <div className="row-between panel-heading"><h2>{title}</h2>
      <Link className="button ghost text-button" href={href}>{linkLabel}<ArrowRight size={15} aria-hidden /></Link></div>
    {failure ? <p className="notice tone-danger" role="alert">Не загрузилось. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>
      : data === undefined ? <Spinner />
      : isEmpty(data) ? <p className="muted text-small">{empty}</p> : children(data)}
  </Card>;
}

export type Task = { text: string; action: string; href: string };
export function Tasks({ items }: { items: Task[] }) {
  return items.length > 0 && <Card className="panel tasks"><h2>Нужно сделать</h2>
    <ul className="steps">{items.map(({ text, action, href }) => <li key={text}><span>{text}</span><Link href={href}>{action}</Link></li>)}</ul></Card>;
}

export function Orders({ items, workspace }: { items: Order[]; workspace: Workspace }) {
  return <Table label="Последние заказы">
    <thead><tr><th scope="col">Заказ</th><th scope="col">Цена</th><th scope="col">Статус</th></tr></thead>
    <tbody>{items.slice(0, ROWS).map(item => {
      const { label, tone } = orderStates[item.order.state];
      return <tr key={item.order.id}>
        <th scope="row"><Link className="row-link" href={`/${workspace}/orders/${item.order.id}`}>{orderTitle(item)}</Link>
          <small>от {moscowTime(item.order.confirmedAt)}</small></th>
        <td className="no-wrap"><strong>{formatRubles(item.price)}</strong></td>
        <td><StatusBadge tone={tone}>{label}</StatusBadge>{item.hasOpenDispute && <small>открыт спор</small>}</td>
      </tr>;
    })}</tbody>
  </Table>;
}

const loadEvents = (signal: AbortSignal) => loadNotifications(undefined, signal);
export function Events({ workspace, className }: { workspace: Workspace; className?: string }) {
  return <Panel className={className} source={useResource(loadEvents)} title="Последние события" href={`/${workspace}/notifications`} linkLabel="Все уведомления"
    empty="Событий пока нет." isEmpty={({ items }) => !items.length}>
    {({ items }) => <ul className="events">{items.slice(0, ROWS).map(item => {
      const href = notificationHref(item, workspace);
      const title = notificationTitle(item);
      return <li key={item.id}>
        <span className={`event-icon tone-${item.readAt ? "neutral" : "accent"}`}><Bell size={16} aria-hidden /></span>
        <div>{href ? <Link className="row-link" href={href} onClick={() => { if (!item.readAt) markRead(item).catch(() => undefined); }}>{title}</Link> : <strong>{title}</strong>}
          {!item.readAt && <span className="sr-only">, не прочитано</span>}</div>
        <time dateTime={item.occurredAt}>{moscowTime(item.occurredAt)}</time>
      </li>;
    })}</ul>}
  </Panel>;
}
