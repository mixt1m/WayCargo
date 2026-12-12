"use client";

import { useState, type FormEvent } from "react";
import { FormField, Input } from "@/components/ui/fields";
import { Button } from "@/components/ui/primitives";
import { acceptedFiles, fileError, fileHint } from "./document-api";

export function FileForm({ id, label, submitLabel, busy, failure, onSubmit }: {
  id: string; label: string; submitLabel: string; busy: boolean; failure?: string; onSubmit: (file: File) => void;
}) {
  const [file, setFile] = useState<File>();
  const [error, setError] = useState<string>();
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const problem = fileError(file);
    setError(problem);
    if (file && !problem) onSubmit(file);
  }
  return <form className="form" onSubmit={submit} noValidate>
    <FormField id={id} label={label} description={fileHint} error={error}>
      {props => <Input {...props} type="file" accept={acceptedFiles} onChange={event => { setFile(event.target.files?.[0]); setError(undefined); }} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>{submitLabel}</Button>
  </form>;
}
