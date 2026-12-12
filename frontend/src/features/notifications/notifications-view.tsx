"use client";

import Link from "next/link";
import { useState } from "react";
import { errorMessage } from "@/api/errors";
import { useCursorPages } from "@/api/use-resource";
import type { Workspace } from "@/components/layout/navigation";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner } from "@/components/ui/primitives";
import { formatDateTime } from "@/lib/format";
import { defaultTimeZone } from "@/lib/time-zones";
import { loadNotifications, markRead } from "./notification-api";
import { notificationHref, notificationTitle, type Notification } from "./notification-model";

export function NotificationsView({ workspace }: { workspace: Workspace }) {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadNotifications);
  const [read, setRead] = useState<ReadonlySet<string>>(new Set());
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string>();

  if (failure) return <Card><ErrorState title="Уведомления не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) return <Card><EmptyState title="Уведомлений пока нет"><p>Здесь появятся события по вашим грузам, откликам, заказам и документам.</p></EmptyState></Card>;

  const isNew = (item: Notification) => !item.readAt && !read.has(item.id);
  const unread = data.items.filter(isNew);

  async function mark(items: Notification[]) {
    setBusy(true);
    setProblem(undefined);
    try {
      // One by one: the API has no command for several notifications.
      for (const item of items) {
        await markRead(item);
        setRead(current => new Set(current).add(item.id));
      }
    } catch (error) {
      setProblem(errorMessage(error));
    }
    setBusy(false);
  }

  return <div className="stack">
    {problem && <p className="notice tone-danger" role="alert">{problem}</p>}
    <Card className="panel">
      <div className="row-between"><h2>События</h2>
        {unread.length > 0 && <Button variant="secondary" loading={busy} onClick={() => void mark(unread)}>Прочитать все на странице</Button>}</div>
      <ul className="notifications">{data.items.map(item => {
        const href = notificationHref(item, workspace);
        const title = notificationTitle(item);
        const fresh = isNew(item);
        return <li key={item.id} className={fresh ? "unread" : undefined}>
          <div>
            {/* Opening counts as reading; the page does not wait for the answer. */}
            {href ? <Link href={href} onClick={() => { if (fresh) markRead(item).catch(() => undefined); }}>{title}</Link> : <span>{title}</span>}
            {fresh && <span className="sr-only">, не прочитано</span>}
            <small>{formatDateTime(item.occurredAt, defaultTimeZone)} МСК</small>
          </div>
          {fresh && <Button variant="secondary" disabled={busy} aria-label={`Прочитано: ${title}`} onClick={() => void mark([item])}>Прочитано</Button>}
        </li>;
      })}</ul>
    </Card>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </div>;
}
