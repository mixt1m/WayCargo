import { FormField, Input } from "@/components/ui/fields";
import { MAX_SEARCH_RADIUS_KM, MIN_SEARCH_RADIUS_KM } from "./trip-model";

export function SearchRadiusField({ value, error, disabled, onChange }: {
  value: string; error?: string; disabled?: boolean; onChange: (value: string) => void;
}) {
  return <FormField id="searchRadiusKm" label="Радиус поиска, км" error={error}
    description="Максимальное расстояние от маршрута до точек погрузки и выгрузки. Не является дополнительным пробегом.">
    {props => <Input {...props} className="short" type="number" inputMode="numeric" required
      min={MIN_SEARCH_RADIUS_KM} max={MAX_SEARCH_RADIUS_KM} step={1} value={value}
      disabled={disabled} onChange={event => onChange(event.target.value)} />}
  </FormField>;
}
