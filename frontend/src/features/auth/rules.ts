// The same rules the server applies; the server stays authoritative.
export const passwordHint = "От 10 символов, с цифрой и строчной латинской буквой.";

export function passwordError(value: string): string | undefined {
  return value.length >= 10 && value.length <= 128 && /[0-9]/.test(value) && /[a-z]/.test(value) ? undefined : passwordHint;
}

export function nameError(value: string): string | undefined {
  const length = value.trim().length;
  return length > 0 && length <= 100 ? undefined : "Укажите имя, до 100 символов.";
}

export function emailError(value: string): string | undefined {
  return /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(value.trim()) ? undefined : "Укажите адрес полностью, например name@example.ru.";
}

export function phoneError(value: string): string | undefined {
  return !value || /^[0-9+ ()-]{5,32}$/.test(value) ? undefined : "Цифры, пробелы, скобки, + и -, от 5 до 32 символов.";
}
