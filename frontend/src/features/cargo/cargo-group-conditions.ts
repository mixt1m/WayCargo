import { formatCelsius, formatDecimal } from "@/lib/format";
import type { CargoDetails } from "./cargo-model";

type Group = Pick<CargoDetails["groups"][number], "allowedOrientations" | "stackable" | "maxTopMassKg" |
  "requiredTemperature" | "tags" | "constraintsKnown"> & Partial<Pick<CargoDetails["groups"][number], "uniformMass" | "incompatibleTags">>;

export function cargoGroupConditions(group: Group) {
  const temperature = group.requiredTemperature;
  const orientations = group.allowedOrientations;
  return [
    orientations.length > 0 && `Ориентации: ${orientations.join(", ")}`,
    group.stackable
      ? group.maxTopMassKg == null ? "Штабелирование разрешено" : `Допустимая нагрузка сверху: ${formatDecimal(group.maxTopMassKg)} кг`
      : "Штабелирование запрещено",
    temperature && `Температура: от ${formatCelsius(temperature.minCelsius)} до ${formatCelsius(temperature.maxCelsius)} °C`,
    group.tags.length > 0 && `Условия: ${group.tags.join(", ")}`,
    !!group.incompatibleTags?.length && `Несовместимость: ${group.incompatibleTags.join(", ")}`,
    group.uniformMass === false && "Масса распределена неравномерно",
    !group.constraintsKnown && "Ограничения требуют уточнения",
  ].filter(Boolean).join(" · ");
}
