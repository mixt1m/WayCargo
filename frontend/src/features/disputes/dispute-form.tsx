"use client";

import { useState, type FormEvent } from "react";
import { FormField, Input, Textarea } from "@/components/ui/fields";
import { Button } from "@/components/ui/primitives";
import { acceptedFiles, fileError } from "@/features/documents/document-api";
import { MAX_FILES } from "./dispute-api";

export function DisputeForm({ busy, failure, onSubmit }: { busy: boolean; failure?: string; onSubmit: (reason: string, files: File[]) => void }) {
  const [reason, setReason] = useState("");
  const [files, setFiles] = useState<File[]>([]);
  const [errors, setErrors] = useState<{ reason?: string; files?: string }>({});

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const text = reason.trim();
    const broken = files.find(file => fileError(file));
    const found = {
      reason: text && text.length <= 1000 ? undefined : "Опишите, что случилось, до 1000 символов.",
      files: files.length > MAX_FILES ? `Можно приложить не больше ${MAX_FILES} файлов.` : broken && `${broken.name}: ${fileError(broken)}`,
    };
    setErrors(found);
    if (!found.reason && !found.files) onSubmit(text, files);
  }
  return <form className="form" onSubmit={submit} noValidate>
    <FormField id="dispute-reason" label="Что случилось" error={errors.reason}>
      {props => <Textarea {...props} rows={4} value={reason} onChange={event => setReason(event.target.value)} />}
    </FormField>
    <FormField id="dispute-files" label="Файлы, если есть" description={`До ${MAX_FILES} файлов PDF, JPEG или PNG, каждый до 10 МБ.`} error={errors.files}>
      {props => <Input {...props} type="file" multiple accept={acceptedFiles} onChange={event => { setFiles([...event.target.files ?? []]); setErrors({}); }} />}
    </FormField>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Button type="submit" loading={busy}>Открыть спор</Button>
  </form>;
}
