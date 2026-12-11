import type { ComponentProps, ReactNode } from "react";

type FieldBinding = Pick<ComponentProps<"input">, "id" | "aria-describedby" | "aria-invalid">;

export function FormField({ id, label, description, error, children }: {
  id: string;
  label: string;
  description?: string;
  error?: string;
  children: (props: FieldBinding) => ReactNode;
}) {
  const hintId = description ? `${id}-hint` : undefined;
  const errorId = error ? `${id}-error` : undefined;
  return <div className="field">
    <label htmlFor={id}>{label}</label>
    {description && <span id={hintId} className="muted">{description}</span>}
    {children({ id, "aria-describedby": [hintId, errorId].filter(Boolean).join(" ") || undefined, "aria-invalid": !!error || undefined })}
    {error && <span id={errorId} className="error">{error}</span>}
  </div>;
}

export function Input(props: ComponentProps<"input">) {
  return <input {...props} className={`control ${props.className ?? ""}`} />;
}

export function Textarea(props: ComponentProps<"textarea">) {
  return <textarea {...props} className={`control ${props.className ?? ""}`} />;
}

export function Select(props: ComponentProps<"select">) {
  return <select {...props} className={`control ${props.className ?? ""}`} />;
}

export function Checkbox({ label, ...props }: Omit<ComponentProps<"input">, "type"> & { label: string }) {
  return <label className="checkbox"><input {...props} type="checkbox" />{label}</label>;
}
