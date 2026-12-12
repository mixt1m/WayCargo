"use client";

import { useEffect, useRef, useState } from "react";

// Keys are API field paths, so client and server messages land on the same inputs.
export type FormErrors = Record<string, string>;

// After the first attempt messages follow the input; a server answer applies only to the values it was given for.
export function useFormErrors<T>(form: T, validate: (form: T) => FormErrors) {
  const formRef = useRef<HTMLFormElement>(null);
  const [checked, setChecked] = useState(false);
  const [rejected, setRejected] = useState<{ form: T; errors: FormErrors }>();
  const [attempt, setAttempt] = useState(0);
  const invalid = checked ? validate(form) : {};

  useEffect(() => {
    if (attempt) formRef.current?.querySelector<HTMLElement>("[aria-invalid=true]")?.focus();
  }, [attempt]);

  return {
    formRef,
    errors: { ...(rejected?.form === form && rejected.errors), ...invalid } as FormErrors,
    hasInvalid: Object.keys(invalid).length > 0,
    check() {
      setChecked(true);
      const valid = Object.keys(validate(form)).length === 0;
      if (!valid) setAttempt(value => value + 1);
      return valid;
    },
    reject(errors: FormErrors) {
      setRejected({ form, errors });
      setAttempt(value => value + 1);
    },
  };
}
