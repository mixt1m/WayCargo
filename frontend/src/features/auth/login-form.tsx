"use client";

import Link from "next/link";
import { useRouter } from "next/navigation";
import { useEffect, useState, type FormEvent } from "react";
import { errorCode, errorMessage } from "@/api/errors";
import { FormField, Input } from "@/components/ui/fields";
import { Button } from "@/components/ui/primitives";
import { homePath, safeReturnPath } from "@/session/routes";
import { signIn } from "@/session/session";
import { useSession } from "@/session/use-session";

export function LoginForm({ next }: { next?: string }) {
  const session = useSession();
  const router = useRouter();
  const [busy, setBusy] = useState(false);
  const [mfa, setMfa] = useState(false);
  const [failure, setFailure] = useState<string>();

  useEffect(() => {
    if (session.status === "ready") router.replace(safeReturnPath(next) ?? homePath(session.profile.roles));
  }, [next, router, session]);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    setBusy(true);
    setFailure(undefined);
    try {
      await signIn(String(form.get("email")).trim(), String(form.get("password")), form.get("mfaCode")?.toString().trim());
    } catch (error) {
      if (errorCode(error) === "MfaRequired") setMfa(true);
      else setFailure(errorMessage(error));
    } finally {
      setBusy(false);
    }
  }

  return <div className="auth-form">
    <h1>Вход</h1>
    <form className="form" onSubmit={submit} method="post">
      <FormField id="email" label="Почта">{props => <Input {...props} name="email" type="email" autoComplete="username" required />}</FormField>
      <FormField id="password" label="Пароль">{props => <Input {...props} name="password" type="password" autoComplete="current-password" required />}</FormField>
      {mfa && <FormField id="mfa" label="Код подтверждения" description="Шесть цифр из приложения-аутентификатора">
        {props => <Input {...props} name="mfaCode" inputMode="numeric" autoComplete="one-time-code" autoFocus required />}
      </FormField>}
      {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
      <Button type="submit" loading={busy}>Войти</Button>
    </form>
    <div className="auth-links"><Link href="/register">Создать аккаунт</Link><Link href="/forgot-password">Забыли пароль?</Link></div>
  </div>;
}
