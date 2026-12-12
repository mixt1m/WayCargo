"use client";

import Link from "next/link";
import { useState, type FormEvent } from "react";
import { createApiClient, readApiResponse } from "@/api/client";
import { errorCode, errorMessage, fieldErrors } from "@/api/errors";
import { FormField, Input } from "@/components/ui/fields";
import { Button, Spinner } from "@/components/ui/primitives";
import { emailError, passwordError, passwordHint } from "./rules";
import { useLinkToken } from "./use-link-token";

const client = createApiClient();

export function ForgotPasswordForm() {
  const [error, setError] = useState<string>();
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [sent, setSent] = useState(false);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const email = String(new FormData(event.currentTarget).get("email")).trim();
    const invalid = emailError(email);
    setError(invalid);
    setFailure(undefined);
    if (invalid) return;
    setBusy(true);
    try {
      readApiResponse(await client.POST("/api/v1/auth/password-reset/request", { body: { email } }));
      setSent(true);
    } catch (problem) {
      setFailure(errorMessage(problem));
    } finally {
      setBusy(false);
    }
  }

  if (sent) {
    return <div className="auth-form" role="status"><h1>Проверьте почту</h1>
      <p>Если аккаунт с таким адресом есть, на него придёт ссылка для нового пароля.</p>
      <div className="auth-links"><Link href="/login">Ко входу</Link></div></div>;
  }
  return <div className="auth-form">
    <h1>Восстановление пароля</h1>
    <form className="form" onSubmit={submit} method="post" noValidate>
      <FormField id="email" label="Почта" error={error}>{props => <Input {...props} name="email" type="email" autoComplete="username" required />}</FormField>
      {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
      <Button type="submit" loading={busy}>Отправить ссылку</Button>
    </form>
    <div className="auth-links"><Link href="/login">Ко входу</Link></div>
  </div>;
}

export function ResetPasswordForm() {
  const link = useLinkToken();
  const [error, setError] = useState<string>();
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState(false);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!link) return;
    const newPassword = String(new FormData(event.currentTarget).get("password"));
    const invalid = passwordError(newPassword);
    setError(invalid);
    setFailure(undefined);
    if (invalid) return;
    setBusy(true);
    try {
      readApiResponse(await client.POST("/api/v1/auth/password-reset/confirm", { body: { ...link, newPassword } }));
      setDone(true);
    } catch (problem) {
      if (fieldErrors(problem).includes("newPassword")) setError(passwordHint);
      else setFailure(errorCode(problem) === "InvalidInput" ? "Ссылка устарела или уже использована. Запросите новую." : errorMessage(problem));
    } finally {
      setBusy(false);
    }
  }

  if (link === undefined) return <Spinner />;
  if (done) {
    return <div className="auth-form" role="status"><h1>Пароль изменён</h1><p>На всех устройствах нужно войти заново.</p>
      <Link className="button primary" href="/login">Войти</Link></div>;
  }
  if (!link) {
    return <div className="auth-form"><h1>Новый пароль</h1><p>Откройте ссылку из письма целиком или запросите новую.</p>
      <div className="auth-links"><Link href="/forgot-password">Запросить ссылку</Link></div></div>;
  }
  return <div className="auth-form">
    <h1>Новый пароль</h1>
    <form className="form" onSubmit={submit} method="post" noValidate>
      <FormField id="password" label="Пароль" description={error ? undefined : passwordHint} error={error}>
        {props => <Input {...props} name="password" type="password" autoComplete="new-password" required />}
      </FormField>
      {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
      <Button type="submit" loading={busy}>Сохранить пароль</Button>
    </form>
    <div className="auth-links"><Link href="/forgot-password">Запросить новую ссылку</Link></div>
  </div>;
}
