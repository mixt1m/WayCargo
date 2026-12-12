"use client";

import Link from "next/link";
import { useCursorPages } from "@/api/use-resource";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, Table } from "@/components/ui/primitives";
import { adminTime, loadAudit, type AuditEntry } from "./administration-api";

const operations: Record<string, string> = {
  "user.suspended": "Заблокирован пользователь",
  "document.approved": "Одобрен документ",
  "document.rejected": "Отклонён документ",
  "dispute.resolved.v1": "Решён спор",
  "review.hidden": "Скрыт отзыв",
  "review.restored": "Возвращён отзыв",
};

// The API writes this constant itself when a document is approved.
const reasonOf = ({ operation, reason }: AuditEntry) => operation === "document.approved" ? "Проверен вручную" : reason;

export const operationName = ({ operation }: AuditEntry) => operations[operation] ?? operation;

export function AuditLog() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadAudit);
  if (failure) return <Card><ErrorState title="Журнал не загрузился"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>;
  if (!data) return <Card className="panel"><Spinner /></Card>;
  if (!data.items.length && isFirst) return <Card><EmptyState title="Записей пока нет"><p>Здесь появятся решения администраторов.</p></EmptyState></Card>;
  return <Card className="panel">
    <p className="muted text-small table-note">Решения администраторов, сначала новые. Изменить или удалить записи нельзя.</p>
    <Table label="Административный аудит">
      <thead><tr><th scope="col">Действие</th><th scope="col">Причина</th><th scope="col">Администратор</th><th scope="col">Когда</th></tr></thead>
      <tbody>{data.items.map(item => <tr key={item.id}>
        <th scope="row">{operationName(item)}
          {item.userName && <small>{item.userName}</small>}
          {item.operation === "dispute.resolved.v1" && <small><Link href={`/admin/disputes/${item.resourceId}`}>Открыть спор</Link></small>}</th>
        <td><p className="cell-text">{reasonOf(item)}</p></td>
        <td>{item.actorName ?? "имя неизвестно"}</td>
        <td>{adminTime(item.occurredAt)}</td>
      </tr>)}</tbody>
    </Table>
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </Card>;
}
