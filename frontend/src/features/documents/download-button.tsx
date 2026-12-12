"use client";

import { useState } from "react";
import { FileText } from "lucide-react";
import { errorMessage } from "@/api/errors";
import { Button } from "@/components/ui/primitives";
import { documentLink } from "./document-api";

export function DownloadButton({ id, label, className }: { id: string; label: string; className?: string }) {
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState<string>();
  async function open() {
    setBusy(true);
    setFailure(undefined);
    try {
      // The storage answers with an attachment, so the browser saves the file and stays on the page.
      window.location.assign(await documentLink(id));
    } catch (error) {
      setFailure(errorMessage(error));
    }
    setBusy(false);
  }
  return <>
    <Button variant="secondary" className={className} loading={busy} onClick={() => void open()}><FileText size={16} aria-hidden />{label}</Button>
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
  </>;
}
