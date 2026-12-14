import { FormField, Input } from "@/components/ui/fields";
import { Card } from "@/components/ui/primitives";
import type { FormErrors } from "@/lib/use-form-errors";
import { MAX_SEARCH_RADIUS_KM, MIN_SEARCH_RADIUS_KM, type SearchFormValue } from "./trip-model";

export function SearchSettingsFields({ value, errors, onChange }: {
  value: SearchFormValue; errors: FormErrors; onChange: (change: Partial<SearchFormValue>) => void;
}) {
  return <Card className="panel form" role="group" aria-labelledby="matching-title">
    <h2 id="matching-title">Подбор попутных грузов</h2>
    <FormField id="searchRadiusKm" label="Радиус поиска грузов, км" error={errors.searchRadiusKm}
      description="Расстояние от маршрута до каждой из точек погрузки и выгрузки.">
      {props => <Input {...props} className="short" type="number" inputMode="numeric" required
        min={MIN_SEARCH_RADIUS_KM} max={MAX_SEARCH_RADIUS_KM} step={1} value={value.searchRadiusKm}
        onChange={event => onChange({ searchRadiusKm: event.target.value })} />}
    </FormField>
    <div className="form-row">
      {([["maxExtraMeters", "extraKm", "Допустимый дополнительный пробег, км"],
        ["maxExtraSeconds", "extraMinutes", "Допустимое дополнительное время, мин"],
        ["frozenHorizonSeconds", "frozenMinutes", "Защитный интервал маршрута, мин"]] as const).map(([path, name, label]) =>
        <FormField key={path} id={path} label={label} error={errors[path]} description={name === "frozenMinutes"
          ? "Ближайшая часть маршрута, которую требуется сохранить при пересчёте." : undefined}>
          {props => <Input {...props} inputMode={name === "extraKm" ? "decimal" : "numeric"} value={value[name]}
            onChange={event => onChange({ [name]: event.target.value })} />}
        </FormField>)}
    </div>
  </Card>;
}
