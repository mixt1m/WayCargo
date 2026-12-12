import type { components } from "@/api/generated/waycargo-v1";

export type SelfServiceRole = Exclude<components["schemas"]["BusinessRole"], "Administrator">;

const options: readonly { value: SelfServiceRole; label: string; note: string }[] = [
  { value: "Shipper", label: "Отправитель", note: "Публикую грузы и выбираю перевозчика" },
  { value: "Driver", label: "Перевозчик", note: "Вожу грузы на своей машине" },
];

export function RoleChoices({ value, onChange, error }: {
  value: readonly SelfServiceRole[]; onChange: (value: SelfServiceRole[]) => void; error?: string;
}) {
  return <fieldset className="choices" aria-describedby={error ? "roles-error" : undefined}>
    <legend>Роль, можно выбрать обе</legend>
    {options.map(option => <label className="choice" key={option.value}>
      <input type="checkbox" checked={value.includes(option.value)}
        onChange={event => onChange(options.map(item => item.value)
          .filter(role => role === option.value ? event.target.checked : value.includes(role)))} />
      <span><strong>{option.label}</strong><small>{option.note}</small></span>
    </label>)}
    {error && <span id="roles-error" className="error text-small">{error}</span>}
  </fieldset>;
}
