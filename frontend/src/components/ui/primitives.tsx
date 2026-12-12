import type { ComponentProps, ReactNode } from "react";
import { AlertCircle, Inbox, LoaderCircle } from "lucide-react";

type ButtonProps = ComponentProps<"button"> & {
  variant?: "primary" | "secondary" | "ghost";
  loading?: boolean;
};

export function Button({ variant = "primary", loading, className = "", children, disabled, type = "button", ...props }: ButtonProps) {
  return <button {...props} type={type} className={`button ${variant} ${className}`} disabled={disabled || loading} aria-busy={loading}>
    {loading && <LoaderCircle aria-hidden size={16} className="spinning" />}{children}
  </button>;
}

export function IconButton({ label, ...props }: Omit<ButtonProps, "children" | "aria-label"> & { label: string; children: ReactNode }) {
  return <Button variant="ghost" {...props} aria-label={label} className={`icon-button ${props.className ?? ""}`} />;
}

export function Card({ className = "", ...props }: ComponentProps<"section">) {
  return <section {...props} className={`card ${className}`} />;
}

export function StatCard({ label, value, note, icon, tone = "accent" }: {
  label: ReactNode; value: ReactNode; note: string; icon: ReactNode; tone?: Tone;
}) {
  return <Card className="stat">
    <div><h2>{label}</h2><strong>{value}</strong><p>{note}</p></div>
    <span className={`stat-icon tone-${tone}`} aria-hidden="true">{icon}</span>
  </Card>;
}

export type Tone = "accent" | "success" | "warning" | "danger" | "neutral";

export function Badge({ children, tone = "neutral" }: { children: ReactNode; tone?: Tone }) {
  return <span className={`badge tone-${tone}`}>{children}</span>;
}

export function StatusBadge({ children, tone }: { children: ReactNode; tone: Tone }) {
  return <Badge tone={tone}><span className="status-dot" aria-hidden="true" />{children}</Badge>;
}

export function Table({ label, children }: { label: string; children: ReactNode }) {
  return <div className="table-scroll" tabIndex={0} role="region" aria-label={label}>
    <table><caption className="sr-only">{label}</caption>{children}</table>
  </div>;
}

export function ProgressBar({ label, value, tone = "accent" }: { label: string; value: number; tone?: Tone }) {
  return <progress className={`progress tone-${tone}`} aria-label={label} max={100} value={value} />;
}

export function CursorPagination({ onPrevious, onNext, busy }: { onPrevious?: () => void; onNext?: () => void; busy?: boolean }) {
  return <nav className="pagination" aria-label="Страницы списка">
    <Button variant="secondary" disabled={!onPrevious || busy} onClick={onPrevious}>Назад</Button>
    <Button variant="secondary" disabled={!onNext || busy} onClick={onNext}>Далее</Button>
  </nav>;
}

export function Skeleton() {
  return <div className="skeleton" aria-hidden="true" />;
}

export function Spinner({ label = "Загрузка…" }: { label?: string }) {
  return <span className="spinner" role="status"><LoaderCircle aria-hidden size={18} className="spinning" />{label}</span>;
}

export function EmptyState({ title, children }: { title: string; children?: ReactNode }) {
  return <div className="message"><Inbox aria-hidden size={24} /><strong>{title}</strong>{children}</div>;
}

export function ErrorState({ title, children }: { title: string; children?: ReactNode }) {
  return <div className="message error" role="alert"><AlertCircle aria-hidden size={24} /><strong>{title}</strong>{children}</div>;
}

export function Feedback({ children }: { children: ReactNode }) {
  return <div role="status" className={children ? "feedback tone-accent" : "sr-only"}>{children}</div>;
}
