"use client";

import { useEffect, useRef, useState } from "react";
import { Sparkles } from "lucide-react";
import type { components } from "@/api/generated/waycargo-v1";
import { Button } from "@/components/ui/primitives";
import { api } from "@/session/session";

export const AI_DESCRIPTION_NOTICE = "Описание создано ИИ. Проверьте его перед публикацией";

export function CargoDescriptionSuggestion({ body, hasDescription, onUse }: {
  body: components["schemas"]["CargoDescriptionRequest"] | undefined;
  hasDescription: boolean;
  onUse: (description: string) => void;
}) {
  const request = useRef<AbortController | null>(null);
  const [busy, setBusy] = useState(false);
  const [suggestion, setSuggestion] = useState<string>();
  const [failure, setFailure] = useState<string>();

  // The form remounts this component whenever the submitted characteristics change.
  useEffect(() => () => request.current?.abort(), []);

  async function generate() {
    if (!body || request.current) return;
    const controller = new AbortController();
    request.current = controller;
    setBusy(true);
    setSuggestion(undefined);
    setFailure(undefined);
    try {
      const { data, response, error } = await api.POST("/api/v1/ai/cargo-description", {
        body, signal: controller.signal,
      });
      if (controller.signal.aborted) return;
      if (data?.description) {
        setSuggestion(data.description);
      } else if (response.status === 429) {
        setFailure("Лимит генерации исчерпан. Попробуйте позже или заполните описание вручную.");
      } else if (response.status === 422) {
        setFailure(error && "errors" in error && error.errors && "title" in error.errors
          ? "Проверьте название груза. Уберите из него адрес, имя и контактные данные."
          : "Проверьте характеристики грузовых мест.");
      } else {
        setFailure("Генерация сейчас недоступна. Вы можете заполнить описание вручную.");
      }
    } catch {
      if (!controller.signal.aborted) setFailure("Генерация сейчас недоступна. Вы можете заполнить описание вручную.");
    } finally {
      if (!controller.signal.aborted) {
        request.current = null;
        setBusy(false);
      }
    }
  }

  return <div className="form">
    <div><Button variant="secondary" disabled={!body} loading={busy} onClick={generate} aria-describedby="cargo-ai-disclosure">
      {!busy && <Sparkles size={16} aria-hidden />}{busy ? "Генерируем описание…" : "Сгенерировать описание"}
    </Button></div>
    <p id="cargo-ai-disclosure" className="muted text-small">
      {!body && "Заполните название и характеристики грузовых мест. "}
      Название и характеристики мест будут переданы сервису GigaChat. Удалите персональные данные из названия.
    </p>
    <div aria-live="polite">
      {failure && <p className="notice tone-warning">{failure}</p>}
      {suggestion && <div className="notice form">
        <p>{suggestion}</p>
        <p className="muted text-small">{AI_DESCRIPTION_NOTICE}</p>
        <div><Button variant="secondary" onClick={() => { onUse(suggestion); setSuggestion(undefined); }}>
          {hasDescription ? "Заменить описание" : "Использовать описание"}
        </Button></div>
      </div>}
    </div>
  </div>;
}
