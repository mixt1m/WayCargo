import { Plus, Trash2 } from "lucide-react";
import { FormField, Input, Select } from "@/components/ui/fields";
import { Button, Card, IconButton } from "@/components/ui/primitives";
import { vehicleTitle, type Vehicle } from "@/features/fleet/vehicle-model";
import { timeZoneLabel } from "@/lib/time-zones";
import type { FormErrors } from "@/lib/use-form-errors";
import { costLabels, emptyRest, type JourneyFormValue } from "./trip-model";

export function VehicleField({ vehicles, value, error, onChange }: {
  vehicles: Vehicle[]; value: string; error?: string; onChange: (value: string) => void;
}) {
  return <FormField id="vehicleId" label="На чём едете" error={error}>
        {props => <Select {...props} value={value} onChange={event => onChange(event.target.value)}>
          <option value="">Выберите автомобиль</option>
          {value && !vehicles.some(vehicle => vehicle.id === value) && <option value={value}>Прежний автомобиль (отключён)</option>}
          {vehicles.map(item => <option key={item.id} value={item.id}>{vehicleTitle(item)}</option>)}
        </Select>}
      </FormField>;
}

export function TripDateField({ name, label, zone, value, error, onChange }: {
  name: "departure" | "latestEnd"; label: string; zone: string; value: string;
  error?: string; onChange: (value: string) => void;
}) {
  return <FormField id={name} label={label} description={`Время местное, ${timeZoneLabel(zone)}`} error={error}>
    {props => <Input {...props} className="date" type="datetime-local" value={value}
      onChange={event => onChange(event.target.value)} />}
  </FormField>;
}

export function RestFields({ zone, unavailable, errors, onChange, fixedRests }: {
  zone: string; unavailable: JourneyFormValue["unavailable"]; errors: FormErrors;
  onChange: (value: JourneyFormValue["unavailable"]) => void; fixedRests?: Set<string>;
}) {
  return <Card className="panel form" role="group" aria-labelledby="rest-title">
      <div><h2 id="rest-title">Когда вы не едете</h2><p className="muted text-small">Сон и другие перерывы по часам. Время по старту, {timeZoneLabel(zone)}</p></div>
      {!!fixedRests?.size && <p className="muted text-small">Прошедшие перерывы и перерывы в защитном интервале закреплены.</p>}
      {unavailable.map((rest, index) => <fieldset className="rest-row" key={rest.key} disabled={fixedRests?.has(rest.key)}>
        <PeriodFields path={`unavailable[${index}]`} labels={[`Перерыв ${index + 1}, начало`, "Конец"]} value={rest}
          error={errors[`unavailable[${index}]`]} onChange={value => onChange(unavailable.map(item => item.key === rest.key ? { ...item, ...value } : item))} />
        <IconButton label={`Удалить перерыв ${index + 1}`} onClick={() => onChange(unavailable.filter(item => item.key !== rest.key))}><Trash2 size={16} aria-hidden /></IconButton>
      </fieldset>)}
      <Button variant="secondary" disabled={unavailable.length >= 100} onClick={() => onChange([...unavailable, emptyRest()])}><Plus size={16} aria-hidden />Добавить перерыв</Button>
    </Card>;
}

export function CostFields({ costs, errors, onChange }: {
  costs: JourneyFormValue["costs"]; errors: FormErrors; onChange: (value: JourneyFormValue["costs"]) => void;
}) {
  return <details className="more" open={Object.keys(errors).some(path => path.startsWith("costs.")) || undefined}>
        <summary>Расходы на дорогу</summary>
        <div className="form">
          <p className="muted text-small">Помогут оценить, сколько останется после расходов. Можно не заполнять</p>
          <div className="cost-grid">{(Object.keys(costLabels) as (keyof typeof costLabels)[]).map(name =>
            <FormField key={name} id={`costs.${name}`} label={costLabels[name]} error={errors[`costs.${name}`]}>
              {props => <Input {...props} inputMode="decimal" value={costs[name]} onChange={event => onChange({ ...costs, [name]: event.target.value })} />}
            </FormField>)}</div>
        </div>
      </details>;
}

export function PeriodFields({ path, labels, value, error, onChange }: {
  path: string; labels: [string, string]; value: { start: string; end: string }; error?: string;
  onChange: (change: { start?: string; end?: string }) => void;
}) {
  return <div className="form-row">{(["start", "end"] as const).map((name, index) =>
    <FormField key={name} id={index ? `${path}.${name}` : path} label={labels[index]} error={index ? undefined : error}>
      {props => <Input {...props} aria-invalid={!!error || undefined} type="datetime-local" value={value[name]} onChange={event => onChange({ [name]: event.target.value })} />}
    </FormField>)}</div>;
}
