"use client";

import Link from "next/link";
import { useState, type FormEvent } from "react";
import { createApiClient, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors } from "@/api/errors";
import { FormField, Input } from "@/components/ui/fields";
import { Button } from "@/components/ui/primitives";
import { RoleChoices, type SelfServiceRole } from "./role-choices";
import { emailError, nameError, passwordError, passwordHint } from "./rules";

const client = createApiClient();
type Errors = Partial<Record<"email" | "displayName" | "password" | "roles", string>>;

export function RegisterForm() {
  const [roles, setRoles] = useState<SelfServiceRole[]>([]);
  const [errors, setErrors] = useState<Errors>({});
  const [failure, setFailure] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [sentTo, setSentTo] = useState<string>();

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const form = new FormData(event.currentTarget);
    const body = {
      email: String(form.get("email")).trim(), displayName: String(form.get("displayName")).trim(),
      password: String(form.get("password")), roles,
    };
    const found: Errors = {
      email: emailError(body.email), displayName: nameError(body.displayName), password: passwordError(body.password),
      roles: roles.length ? undefined : "Выберите хотя бы одну роль.",
    };
    setErrors(found);
    setFailure(undefined);
    if (Object.values(found).some(Boolean)) return;

    setBusy(true);
    try {
      readApiResponse(await client.POST("/api/v1/auth/register", { body }));
      setSentTo(body.email);
    } catch (error) {
      setErrors(Object.fromEntries(fieldErrors(error).map(field => [field, "Сервер не принял это значение."])));
      setFailure(errorMessage(error));
    } finally {
      setBusy(false);
    }
  }

  if (sentTo) {
    return <div className="auth-form" role="status">
      <h1>Проверьте почту</h1>
      <p>Письмо отправлено на {sentTo}. Откройте ссылку из него, чтобы завершить регистрацию. Она действует 24 часа.</p>
      <p>Письма нет? Проверьте «Спам» или зарегистрируйтесь с этим адресом ещё раз, придёт новое.</p>
      <div className="auth-links"><Link href="/login">Ко входу</Link>
        <Button variant="ghost" className="text-button" onClick={() => setSentTo(undefined)}>Заполнить заново</Button></div>
    </div>;
  }

  return <div className="auth-form">
    <h1>Регистрация</h1>
    <form className="form" onSubmit={submit} method="post" noValidate>
      <FormField id="displayName" label="Имя" error={errors.displayName}>{props => <Input {...props} name="displayName" autoComplete="name" required />}</FormField>
      <FormField id="email" label="Почта" error={errors.email}>{props => <Input {...props} name="email" type="email" autoComplete="username" required />}</FormField>
      <FormField id="password" label="Пароль" description={errors.password ? undefined : passwordHint} error={errors.password}>
        {props => <Input {...props} name="password" type="password" autoComplete="new-password" required />}
      </FormField>
      <RoleChoices value={roles} onChange={setRoles} error={errors.roles} />
      {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
      <Button type="submit" loading={busy}>Зарегистрироваться</Button>
    </form>
    <p>Уже есть аккаунт? <Link href="/login">Войти</Link></p>
  </div>;
}
