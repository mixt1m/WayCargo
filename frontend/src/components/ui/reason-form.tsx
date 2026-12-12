"use client";

import { useState, type FormEvent } from "react";
import { FormField, Textarea } from "./fields";
import { Button } from "./primitives";

export function ReasonForm({ busy, failure, submitLabel, maxLength = 1000, label = "Причина", emptyMessage = "Напишите причину", onSubmit }: {
  busy: boolean; failure?: string; maxLength?: number; label?: string; emptyMessage?: string; submitLabel: string; onSubmit: (reason: string) => void;
}) {
  const [reason, setReason] = useState("");
  const [error, setError] = useState<string>();
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const valid = !!reason.trim() && reason.trim().length <= maxLength;
    setError(valid ? undefined : `${emptyMessage}, до ${maxLength} символов.`);
    if (valid) onSubmit(reason.trim());
  }
  return <form className="form" onSubmit={submit} noValidate>
    <FormField id="reason" label={label} error={error}>
      {props => <Textarea {...props} rows={3} value={reason} onChange={event => setReason(event.target.value)} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>{submitLabel}</Button>
  </form>;
}
