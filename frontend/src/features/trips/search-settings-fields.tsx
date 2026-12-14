import { FormField, Input, Select } from "@/components/ui/fields";
import { Card } from "@/components/ui/primitives";
import type { FormErrors } from "@/lib/use-form-errors";
import { MAX_SEARCH_RADIUS_KM, MIN_SEARCH_RADIUS_KM, type SearchFormValue } from "./trip-model";

export function SearchSettingsFields({ value, errors, onChange }: {
  value: SearchFormValue; errors: FormErrors; onChange: (change: Partial<SearchFormValue>) => void;
}) {
  return <Card className="panel form" role="group" aria-labelledby="matching-title">
    <h2 id="matching-title">Подбор попутных грузов</h2>
    <FormField id="finishMode" label="Режим завершения рейса"
      description="Гибкий режим разрешает продлить поездку после первоначально запланированных обязательных точек и завершить её в точке последней выгрузки. Новый финиш применяется после вашего согласия при отклике и подтверждения отправителем.">
      {props => <Select {...props} value={value.finishMode}
        onChange={event => onChange({ finishMode: event.target.value === "Flexible" ? "Flexible" : "Fixed" })}>
        <option value="Fixed">Завершить рейс в указанной точке</option>
        <option value="Flexible">Гибкий финиш в точке последней выгрузки</option>
      </Select>}
    </FormField>
    {value.finishMode === "Flexible" && <FormField id="maxFinishDistanceKm" label="Максимальное удаление финиша, км"
      description="Расстояние по прямой от первоначального финиша, даже если его уже меняли в этом рейсе."
      error={errors.maxFinishDistanceKm}>
      {props => <Input {...props} className="short" type="number" inputMode="numeric" min={0} max={500}
        step={1} required value={value.maxFinishDistanceKm}
        onChange={event => onChange({ maxFinishDistanceKm: event.target.value })} />}
    </FormField>}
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
