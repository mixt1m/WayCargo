"use client";

import Link from "next/link";
import { useState } from "react";
import { useDecision } from "@/api/use-decision";
import { useCursorPages } from "@/api/use-resource";
import { Dialog } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, EmptyState, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { Stars } from "@/features/reviews/stars";
import { adminTime, loadAdminReviews, moderateReview, type Review } from "./administration-api";

const messages = {
  StateConflict: "Отзыв уже изменён. Список обновлён.",
  PreconditionFailed: "Отзыв уже изменён. Список обновлён.",
  NotFound: "Отзыва больше нет. Список обновлён.",
};

export function ReviewModeration() {
  const { data, failure, reload, isFirst, onPrevious, onNext } = useCursorPages(loadAdminReviews);
  const { busy, notice, decide, failureOf } = useDecision(reload, messages);
  const [done, setDone] = useState<string>();

  async function moderate(review: Review, reason: string) {
    setDone(undefined);
    if (await decide(review, `${review.hidden ? "restore" : "hide"}:${reason}`, key => moderateReview(review, reason, key))) {
      setDone(review.hidden ? "Отзыв восстановлен." : "Отзыв скрыт.");
      reload();
    }
  }

  return <div className="stack">
    {notice && <p className="notice tone-warning" role="alert">{notice}</p>}
    {done && <p className="notice tone-success" role="status">{done}</p>}
    {failure ? <Card><ErrorState title="Отзывы не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>
      : !data ? <Card className="panel"><Spinner /></Card>
      : !data.items.length && isFirst ? <Card><EmptyState title="Отзывов пока нет"><p>Участники могут оставить отзывы после закрытия заказа.</p></EmptyState></Card>
      : <Card className="panel">
        <Table label="Отзывы">
          <thead><tr><th scope="col">Отзыв</th><th scope="col">Автор</th><th scope="col">Получатель</th><th scope="col">Статус</th><th scope="col">Действия</th></tr></thead>
          <tbody>{data.items.map(review => <tr key={review.id}>
            <th scope="row"><Stars rating={review.rating} />
              <p className="cell-text">{review.comment ?? <span className="muted">Без комментария</span>}</p>
              <small>{adminTime(review.createdAt)} · <Link href={`/admin/orders/${review.orderId}`}>Заказ</Link></small></th>
            <td className="cell-text">{review.authorName ?? review.authorId}</td>
            <td className="cell-text">{review.recipientName ?? review.recipientId}
              <div className="muted text-small">{review.recipientRole === "Driver" ? "Перевозчик" : "Отправитель"}</div></td>
            <td><StatusBadge tone={review.hidden ? "neutral" : "success"}>{review.hidden ? "Скрыт" : "Опубликован"}</StatusBadge></td>
            <td><Dialog trigger={<Button variant="secondary">{review.hidden ? "Вернуть" : "Скрыть"}</Button>} title={review.hidden ? "Вернуть отзыв" : "Скрыть отзыв"}
              description={review.hidden ? "Отзыв снова появится в списке, оценка вернётся в рейтинг получателя." : "Отзыв пропадёт из списка и перестанет учитываться в рейтинге получателя."}>
              <ReasonForm busy={busy} failure={failureOf(review)} submitLabel={review.hidden ? "Вернуть" : "Скрыть"} onSubmit={reason => void moderate(review, reason)} />
            </Dialog></td>
          </tr>)}</tbody>
        </Table>
      </Card>}
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </div>;
}
