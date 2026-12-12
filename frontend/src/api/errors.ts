import { HttpError } from "./client";

const messages: Record<string, string> = {
  InvalidCredentials: "Неверная почта, пароль или код подтверждения.",
  EmailNotConfirmed: "Почта ещё не подтверждена. Откройте ссылку из письма или зарегистрируйтесь повторно с этим адресом, чтобы получить новое.",
  AccountSuspended: "Аккаунт заблокирован администратором.",
  Forbidden: "Недостаточно прав для этого действия.",
  Unauthorized: "Сессия завершена. Войдите снова.",
  NotFound: "Запись не найдена или недоступна.",
  InvalidInput: "Проверьте заполненные поля.",
  StateConflict: "Состояние изменилось. Обновите данные и повторите.",
  PreconditionFailed: "Данные изменились, пока вы их редактировали.",
  ProviderUnavailable: "Сервис временно недоступен. Повторите позже.",
};

export function errorCode(error: unknown): string | undefined {
  return error instanceof HttpError ? error.problem?.code : undefined;
}

export function errorMessage(error: unknown): string {
  if (!(error instanceof HttpError)) return "Нет связи с сервером. Проверьте подключение и повторите.";
  if (error.status === 429) {
    const seconds = Number(error.retryAfter);
    return seconds > 0 ? `Слишком много попыток. Повторите через ${seconds} с.` : "Слишком много попыток. Повторите позже.";
  }
  return messages[error.problem?.code ?? ""] ?? "Не удалось выполнить запрос. Повторите позже.";
}

export function isStale(error: unknown): boolean {
  return error instanceof HttpError && error.status === 412;
}

export function fieldErrors(error: unknown): string[] {
  return error instanceof HttpError ? Object.keys(error.problem?.errors ?? {}) : [];
}
