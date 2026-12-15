"use client";

import { useCallback, useState, type FormEvent } from "react";
import { HttpError } from "@/api/client";
import { errorMessage } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { useResource } from "@/api/use-resource";
import { FormField, Textarea } from "@/components/ui/fields";
import { Button, Card, Spinner } from "@/components/ui/primitives";
import type { Side } from "@/features/orders/order-model";
import { createReview, loadOwnReview, MAX_COMMENT, type OwnReview } from "./review-api";
import { Stars } from "./stars";

const ratings = ["Очень плохо", "Плохо", "Нормально", "Хорошо", "Отлично"];

export function OrderReview({ orderId, side }: { orderId: string; side: Side }) {
  const { data, failure, reload } = useResource(useCallback((signal: AbortSignal) => loadOwnReview(orderId, signal), [orderId]));
  const recipient = side === "shipper" ? "перевозчика" : "отправителя";
  return <Card className="panel"><h2>{data && !data.review ? `Оцените ${recipient}` : "Ваш отзыв"}</h2>
    {failure ? <p className="notice tone-danger" role="alert">Отзыв не загрузился. {failure} <Button variant="secondary" onClick={reload}>Повторить</Button></p>
      : !data ? <Spinner />
      : data.review ? <Written review={data.review} />
      : <ReviewForm orderId={orderId} onDone={reload} />}
  </Card>;
}

function Written({ review: { rating, comment, hidden } }: { review: OwnReview }) {
  return <div className="written-review">
    <Stars rating={rating} />
    {comment && <p className="description">{comment}</p>}
    {hidden && <p className="notice tone-warning">Администратор скрыл отзыв. Другие его не видят, и в рейтинг он не входит.</p>}
  </div>;
}

function ReviewForm({ orderId, onDone }: { orderId: string; onDone: () => void }) {
  const commandKey = useCommandKey();
  const [rating, setRating] = useState<number>();
  const [comment, setComment] = useState("");
  const [errors, setErrors] = useState<{ rating?: string; comment?: string }>({});
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const text = comment.trim();
    const found = { rating: rating ? undefined : "Поставьте оценку.", comment: text.length > MAX_COMMENT ? `Комментарий длиннее ${MAX_COMMENT} символов.` : undefined };
    setErrors(found);
    setFailure(undefined);
    if (!rating || found.comment) return;
    setBusy(true);
    try {
      await createReview(orderId, rating, text || null, commandKey([rating, text]));
      onDone();
    } catch (error) {
      // The review was already written in another tab: the card shows it.
      if (error instanceof HttpError && error.status === 409) onDone();
      else setFailure(errorMessage(error));
    }
    setBusy(false);
  }

  return <form className="form review-form" onSubmit={submit} noValidate>
    <p className="muted text-small">Оценка и комментарий появятся в отзывах о получателе. Изменить отзыв потом нельзя.</p>
    <fieldset className="rating-choice" aria-describedby={errors.rating ? "rating-error" : undefined}>
      <legend>Оценка</legend>
      <div>{ratings.map((label, index) => <label key={label}>
        <input type="radio" name="rating" value={index + 1} checked={rating === index + 1} onChange={() => setRating(index + 1)} />
        <span><strong>{index + 1}</strong>{label}</span>
      </label>)}</div>
      {errors.rating && <span id="rating-error" className="error text-small">{errors.rating}</span>}
    </fieldset>
    <FormField id="review-comment" label="Комментарий, если хотите" description="Исключите имена, контакты, адреса и другие приватные данные." error={errors.comment}>
      {props => <Textarea {...props} rows={3} value={comment} onChange={event => setComment(event.target.value)} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>Отправить отзыв</Button>
  </form>;
}
