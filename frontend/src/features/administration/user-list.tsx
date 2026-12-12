"use client";

import { useState } from "react";
import { useDecision } from "@/api/use-decision";
import { useCursorPages } from "@/api/use-resource";
import { Dialog } from "@/components/ui/interactive";
import { Button, Card, CursorPagination, ErrorState, Spinner, StatusBadge, Table } from "@/components/ui/primitives";
import { ReasonForm } from "@/components/ui/reason-form";
import { adminTime, loadUsers, suspendUser, type User } from "./administration-api";

const roles: Record<User["account"]["roles"][number], string> = { Driver: "Перевозчик", Shipper: "Отправитель", Administrator: "Администратор" };
const messages = {
  PreconditionFailed: "Данные пользователя изменились. Список обновлён.",
  NotFound: "Пользователя больше нет. Список обновлён.",
};

export function UserList() {
  const { data, failure, reload, onPrevious, onNext } = useCursorPages(loadUsers);
  const { busy, notice, decide, failureOf } = useDecision(reload, messages);
  const [done, setDone] = useState<string>();

  async function suspend(user: User, reason: string) {
    setDone(undefined);
    if (await decide(user.account, `suspend:${reason}`, key => suspendUser(user, reason, key))) {
      setDone(`Пользователь заблокирован: ${user.displayName}.`);
      reload();
    }
  }

  return <div className="stack">
    {notice && <p className="notice tone-warning" role="alert">{notice}</p>}
    {done && <p className="notice tone-success" role="status">{done}</p>}
    {failure ? <Card><ErrorState title="Пользователи не загрузились"><p>{failure}</p><Button onClick={reload}>Повторить</Button></ErrorState></Card>
      : !data ? <Card className="panel"><Spinner /></Card>
      : <Card className="panel">
        <Table label="Пользователи">
          <thead><tr><th scope="col">Пользователь</th><th scope="col">Роли</th><th scope="col">Телефон</th><th scope="col">Статус</th><th scope="col">Действия</th></tr></thead>
          <tbody>{data.items.map(user => <tr key={user.account.id}>
            <th scope="row">{user.displayName}<small>{user.email}</small><small>с {adminTime(user.createdAt)}</small></th>
            <td>{user.account.roles.map(role => roles[role]).join(", ")}</td>
            <td className="no-wrap">{user.phone ?? "—"}</td>
            <td><UserStatus user={user} /></td>
            <td>{user.account.enabled && !user.account.roles.includes("Administrator")
              ? <Dialog trigger={<Button variant="secondary">Заблокировать</Button>} title={`Заблокировать: ${user.displayName}`}
                description="Пользователь сразу выйдет на всех устройствах и не сможет войти. Вернуть доступ через сайт нельзя.">
                <ReasonForm busy={busy} failure={failureOf(user.account)} submitLabel="Заблокировать" maxLength={500} onSubmit={reason => void suspend(user, reason)} />
              </Dialog> : "—"}</td>
          </tr>)}</tbody>
        </Table>
      </Card>}
    {(onPrevious || onNext) && <CursorPagination onPrevious={onPrevious} onNext={onNext} />}
  </div>;
}

function UserStatus({ user: { account, suspendedAt, suspensionReason } }: { user: User }) {
  if (account.enabled) return account.emailConfirmed ? <StatusBadge tone="success">Активен</StatusBadge>
    : <StatusBadge tone="warning">Почта не подтверждена</StatusBadge>;
  return <><StatusBadge tone="danger">Заблокирован</StatusBadge>
    {suspendedAt && <small>{adminTime(suspendedAt)}</small>}
    {suspensionReason && <small className="cell-text">{suspensionReason}</small>}</>;
}
