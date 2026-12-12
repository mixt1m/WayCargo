"use client";

import { useState, type ReactNode } from "react";
import { Upload } from "lucide-react";
import { errorMessage } from "@/api/errors";
import { useCommandKey } from "@/api/use-command-key";
import { Dialog } from "@/components/ui/interactive";
import { Button, StatusBadge } from "@/components/ui/primitives";
import { fileRefusal, uploadDocument } from "./document-api";
import { documentFile, documentStatus, purposes, type AdmissionPurpose, type DocumentDetails } from "./document-model";
import { DownloadButton } from "./download-button";
import { FileForm } from "./file-form";

// One document that admits a driver or a vehicle. `onUploaded` reads the data again, because a new file cancels the old approval.
export function DocumentSlot({ purpose, subjectId, document, title = purposes[purpose], onUploaded }: {
  purpose: AdmissionPurpose; subjectId: string; document: DocumentDetails | undefined; title?: ReactNode; onUploaded: () => Promise<void>;
}) {
  const commandKey = useCommandKey();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  const { label, tone } = documentStatus(document);
  const action = document ? "Заменить" : "Загрузить";

  async function upload(file: File) {
    setBusy(true);
    setFailure(undefined);
    try {
      // The replaced document is a part of the key: the same file sent once more after a rejection is a new command.
      await uploadDocument(purpose, subjectId, file, commandKey([document?.id, file.name, file.size, file.lastModified]));
      await onUploaded();
    } catch (error) {
      setFailure(fileRefusal(error) ?? errorMessage(error));
    }
    setBusy(false);
  }

  return <div className="document-slot">
    <div>
      <div className="document-title"><h3>{title}</h3><StatusBadge tone={tone}>{label}</StatusBadge></div>
      {document && <p className="muted text-small">{documentFile(document)}</p>}
      {document?.state === "Rejected" && document.rejectionReason && <p className="description">Причина отказа: {document.rejectionReason}</p>}
    </div>
    <div className="row-actions">
      {document && <DownloadButton id={document.id} label="Скачать" />}
      {/* A new document remounts the dialog, which closes it after a successful upload. */}
      <Dialog key={document?.id ?? "none"} trigger={<Button variant={document && document.state !== "Rejected" ? "secondary" : "primary"}><Upload size={16} aria-hidden />{action}</Button>}
        title={purposes[purpose]} description="Сайт работает как закрытая демонстрация. Загружайте только учебный файл, не настоящий документ.">
        {document?.state === "Approved" && <p className="notice tone-warning">Одобрение старого файла пропадёт. Пока администратор не проверит новый, строить маршруты и брать грузы не получится.</p>}
        <FileForm id={`${purpose}-${subjectId}`} label="Файл" submitLabel={action} busy={busy} failure={failure} onSubmit={file => void upload(file)} />
      </Dialog>
    </div>
  </div>;
}
