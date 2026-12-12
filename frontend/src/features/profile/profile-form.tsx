"use client";

import { useCallback, useEffect, useState, type FormEvent } from "react";
import { HttpError, readApiResponse } from "@/api/client";
import { errorMessage, fieldErrors } from "@/api/errors";
import type { components } from "@/api/generated/waycargo-v1";
import { FormField, Input } from "@/components/ui/fields";
import { Button, Card, ErrorState, Feedback, Spinner } from "@/components/ui/primitives";
import { RoleChoices, type SelfServiceRole } from "@/features/auth/role-choices";
import { nameError, phoneError } from "@/features/auth/rules";
import { api, refreshSession, updateProfile, type AccountProfile } from "@/session/session";

type Loaded = { profile: AccountProfile; etag: string };
type Errors = Partial<Record<"displayName" | "phone" | "roles", string>>;

async function loadProfile(signal?: AbortSignal): Promise<Loaded> {
  const { data, etag } = readApiResponse(await api.GET("/api/v1/users/me", { signal }));
  return { profile: data!, etag: etag! };
}

export function ProfileForm() {
  const [loaded, setLoaded] = useState<Loaded>();
  const [failure, setFailure] = useState<string>();
  const load = useCallback((signal?: AbortSignal) => loadProfile(signal).then(setLoaded, (error: unknown) => {
    if (!signal?.aborted) setFailure(errorMessage(error));
  }), []);

  useEffect(() => {
    const controller = new AbortController();
    void load(controller.signal);
    return () => controller.abort();
  }, [load]);

  if (loaded) return <Editor initial={loaded} />;
  return <Card className="form-narrow">{failure
    ? <ErrorState title="Профиль не загрузился"><p>{failure}</p>
      <Button onClick={() => { setFailure(undefined); void load(); }}>Повторить</Button></ErrorState>
    : <Spinner />}</Card>;
}

function Editor({ initial }: { initial: Loaded }) {
  const [etag, setEtag] = useState(initial.etag);
  const [displayName, setDisplayName] = useState(initial.profile.displayName);
  const [phone, setPhone] = useState(initial.profile.phone ?? "");
  const [roles, setRoles] = useState(initial.profile.roles.filter(role => role !== "Administrator") as SelfServiceRole[]);
  const [errors, setErrors] = useState<Errors>({});
  const [failure, setFailure] = useState<string>();
  const [saved, setSaved] = useState(false);
  const [busy, setBusy] = useState(false);
  const isAdmin = initial.profile.roles.includes("Administrator");

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const found: Errors = {
      displayName: nameError(displayName), phone: phoneError(phone.trim()),
      roles: isAdmin || roles.length ? undefined : "Выберите хотя бы одну роль.",
    };
    setErrors(found);
    setFailure(undefined);
    setSaved(false);
    if (Object.values(found).some(Boolean)) return;

    setBusy(true);
    try {
      // Absent members keep their value; the administrator role is not editable here.
      const body = { displayName: displayName.trim(), phone: phone.trim() || null, ...(isAdmin ? {} : { roles }) };
      const response = readApiResponse(await api.PATCH("/api/v1/users/me", {
        params: { header: { "If-Match": etag } }, body: body as components["schemas"]["ProfilePatchRequest"],
      }));
      setEtag(response.etag!);
      // The access token still names the previous roles, so a new one is issued before the menu changes.
      if (!isAdmin) await refreshSession();
      updateProfile(response.data!);
      setSaved(true);
    } catch (error) {
      if (error instanceof HttpError && error.status === 412) {
        try {
          setEtag((await loadProfile()).etag);
          setFailure("Профиль изменили в другом окне. Проверьте значения и сохраните ещё раз, чтобы заменить их.");
        } catch (reload) {
          setFailure(errorMessage(reload));
        }
      } else {
        setErrors(Object.fromEntries(fieldErrors(error).map(field => [field, "Сервер не принял это значение."])));
        setFailure(errorMessage(error));
      }
    } finally {
      setBusy(false);
    }
  }

  return <Card className="form-narrow"><form className="form" onSubmit={submit} noValidate>
    <FormField id="email" label="Почта">{props => <Input {...props} value={initial.profile.email} disabled readOnly />}</FormField>
    <FormField id="displayName" label="Имя" error={errors.displayName}>
      {props => <Input {...props} value={displayName} autoComplete="name" onChange={event => setDisplayName(event.target.value)} />}
    </FormField>
    <FormField id="phone" label="Телефон" description="Увидит только вторая сторона заказа после выбора перевозчика" error={errors.phone}>
      {props => <Input {...props} value={phone} type="tel" autoComplete="tel" onChange={event => setPhone(event.target.value)} />}
    </FormField>
    {!isAdmin && <RoleChoices value={roles} onChange={setRoles} error={errors.roles} />}
    {failure && <p className="notice tone-danger" role="alert">{failure}</p>}
    <Feedback>{saved ? "Профиль сохранён" : null}</Feedback>
    <Button type="submit" loading={busy}>Сохранить</Button>
  </form></Card>;
}
