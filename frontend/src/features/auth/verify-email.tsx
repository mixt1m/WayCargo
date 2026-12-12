"use client";

import Link from "next/link";
import { useEffect, useState } from "react";
import { createApiClient, readApiResponse } from "@/api/client";
import { errorCode, errorMessage } from "@/api/errors";
import { Button, Spinner } from "@/components/ui/primitives";
import { useLinkToken } from "./use-link-token";

const client = createApiClient();
type Result = "done" | "invalid" | { message: string };

export function VerifyEmail() {
  const link = useLinkToken();
  const [attempt, setAttempt] = useState(0);
  const [result, setResult] = useState<Result>();

  useEffect(() => {
    if (!link) return;
    const controller = new AbortController();
    client.POST("/api/v1/auth/verify-email", { body: link, signal: controller.signal })
      .then(response => {
        readApiResponse(response);
        setResult("done");
      })
      .catch((error: unknown) => {
        if (controller.signal.aborted) return;
        const code = errorCode(error);
        setResult(code === "InvalidInput" || code === "BadRequest" ? "invalid" : { message: errorMessage(error) });
      });
    return () => controller.abort();
  }, [attempt, link]);

  if (link === null) {
    return <div className="auth-form"><h1>Подтверждение почты</h1><p>Откройте ссылку из письма целиком.</p>
      <div className="auth-links"><Link href="/login">Ко входу</Link></div></div>;
  }
  if (!result) return <Spinner label="Подтверждаем почту…" />;
  if (result === "done") {
    return <div className="auth-form" role="status"><h1>Почта подтверждена</h1><p>Теперь можно войти в аккаунт.</p>
      <Link className="button primary" href="/login">Войти</Link></div>;
  }
  return <div className="auth-form" role="alert">
    <h1>Не удалось подтвердить почту</h1>
    {result === "invalid" ? <>
      <p>Ссылка устарела или не действует. Зарегистрируйтесь с тем же адресом ещё раз, придёт новое письмо.</p>
      <Link className="button primary" href="/register">К регистрации</Link>
    </> : <>
      <p>{result.message}</p>
      <Button onClick={() => { setResult(undefined); setAttempt(attempt + 1); }}>Повторить</Button>
    </>}
  </div>;
}
