"use client";

import Link from "next/link";
import { ClipboardList, FileCheck, Gavel, Users } from "lucide-react";
import { readApiResponse, type CursorPage } from "@/api/client";
import { useResource } from "@/api/use-resource";
import { Table } from "@/components/ui/primitives";
import { operationName } from "@/features/administration/audit-log";
import { loadAudit } from "@/features/administration/administration-api";
import { purposes } from "@/features/documents/document-model";
import { api } from "@/session/session";
import { Greeting, moscowTime, Orders, Panel, ROWS, Stat } from "./widgets";

const WEEK_MS = 7 * 86_400_000;
const query = { limit: 100 };

// The API gives no totals, so one largest page is counted and a longer list is shown with a plus.
const count = ({ items, nextCursor }: CursorPage<unknown>) => `${items.length}${nextCursor ? "+" : ""}`;
// Lists come newest first, so the week is cut off at its first older item.
function countWeek<T>({ items, nextCursor }: CursorPage<T>, since: number, date: (item: T) => string) {
  const recent = items.filter(item => Date.parse(date(item)) >= since).length;
  return `${recent}${nextCursor && recent === items.length ? "+" : ""}`;
}

const loadDocumentQueue = async (signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/documents", { params: { query }, signal })).data!;
const loadOpenDisputes = async (signal: AbortSignal) =>
  readApiResponse(await api.GET("/api/v1/admin/disputes", { params: { query: { ...query, open: true } }, signal })).data!;
const loadLatestOrders = async (signal: AbortSignal) =>
  ({ since: Date.now() - WEEK_MS, page: readApiResponse(await api.GET("/api/v1/admin/orders", { params: { query }, signal })).data! });
const loadLatestUsers = async (signal: AbortSignal) =>
  ({ since: Date.now() - WEEK_MS, page: readApiResponse(await api.GET("/api/v1/admin/users", { params: { query }, signal })).data! });
const loadLatestAudit = (signal: AbortSignal) => loadAudit(undefined, signal);

export function AdminOverview() {
  const documents = useResource(loadDocumentQueue);
  const disputes = useResource(loadOpenDisputes);
  const orders = useResource(loadLatestOrders);
  const users = useResource(loadLatestUsers);
  const audit = useResource(loadLatestAudit);
  return <>
    <Greeting />
    <div className="stats-grid">
      <Stat source={documents} label="Документы на проверке" href="/admin/documents" icon={<FileCheck size={21} />} tone="warning" value={count}
        note={({ items }) => items.length ? `Самый старый: ${moscowTime(items[0].createdAt)}` : "Всё проверено"} />
      <Stat source={disputes} label="Нерешённые споры" href="/admin/disputes" icon={<Gavel size={21} />} tone="danger" value={count}
        note={({ items }) => items.length ? "Заказы не закроются без решения" : "Всё решено"} />
      <Stat source={orders} label="Новые заказы" href="/admin/orders" icon={<ClipboardList size={21} />}
        value={({ page, since }) => countWeek(page, since, item => item.order.confirmedAt)} note={() => "За 7 дней"} />
      <Stat source={users} label="Новые пользователи" href="/admin/users" icon={<Users size={21} />} tone="success"
        value={({ page, since }) => countWeek(page, since, item => item.createdAt)} note={() => "За 7 дней"} />
    </div>
    <div className="dashboard-grid">
      <Panel source={documents} title="Документы на проверке" href="/admin/documents" linkLabel="Проверить" empty="Новых документов нет." isEmpty={data => !data.items.length}>
        {({ items }) => <Table label="Документы на проверке">
          <thead><tr><th scope="col">Документ</th><th scope="col">Владелец</th><th scope="col">Загружен</th></tr></thead>
          <tbody>{items.slice(0, ROWS).map(item => <tr key={item.id}>
            <th scope="row">{purposes[item.purpose]}</th><td>{item.ownerName ?? "имя неизвестно"}</td><td>{moscowTime(item.createdAt)}</td>
          </tr>)}</tbody>
        </Table>}
      </Panel>
      <Panel source={disputes} title="Нерешённые споры" href="/admin/disputes" linkLabel="Все споры" empty="Нерешённых споров нет." isEmpty={data => !data.items.length}>
        {({ items }) => <ul className="steps">{items.slice(0, ROWS).map(item => <li key={item.id}>
          <Link className="row-link dispute-reason" href={`/admin/disputes/${item.id}`}>{item.reason}</Link><small className="muted no-wrap">{moscowTime(item.openedAt)}</small></li>)}</ul>}
      </Panel>
      <Panel source={orders} title="Последние заказы" href="/admin/orders" linkLabel="Все заказы" empty="Заказов пока нет." isEmpty={({ page }) => !page.items.length}>
        {({ page }) => <Orders items={page.items} workspace="admin" />}
      </Panel>
      <Panel source={audit} title="Последние решения" href="/admin/audit" linkLabel="Весь аудит" empty="Решений пока не было." isEmpty={data => !data.items.length}>
        {({ items }) => <ul className="steps">{items.slice(0, ROWS).map(item => <li key={item.id}>
          <span>{operationName(item)}{item.userName && `: ${item.userName}`}</span><small className="muted no-wrap">{moscowTime(item.occurredAt)}</small></li>)}</ul>}
      </Panel>
    </div>
  </>;
}
