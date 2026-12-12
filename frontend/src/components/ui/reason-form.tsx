"use client";

import { useState, type FormEvent } from "react";
import { FormField, Textarea } from "./fields";
import { Button } from "./primitives";

// Rejections and cancellations need a written reason of up to 1000 characters.
export function ReasonForm({ busy, failure, submitLabel, onSubmit }: {
  busy: boolean; failure?: string; submitLabel: string; onSubmit: (reason: string) => void;
}) {
  const [reason, setReason] = useState("");
  const [error, setError] = useState<string>();
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const valid = !!reason.trim() && reason.trim().length <= 1000;
    setError(valid ? undefined : "Напишите причину, до 1000 символов.");
    if (valid) onSubmit(reason.trim());
  }
  return <form className="form dialog-form" onSubmit={submit} noValidate>
    <FormField id="reason" label="Причина" error={error}>
      {props => <Textarea {...props} rows={3} value={reason} onChange={event => setReason(event.target.value)} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>{submitLabel}</Button>
  </form>;
}
