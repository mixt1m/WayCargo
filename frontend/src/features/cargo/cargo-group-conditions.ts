import { formatCelsius, formatDecimal } from "@/lib/format";
import type { CargoDetails } from "./cargo-model";

type Group = Pick<CargoDetails["groups"][number], "size" | "allowedOrientations" | "stackable" | "maxTopMassKg" |
  "requiredTemperature" | "tags" | "constraintsKnown"> & Partial<Pick<CargoDetails["groups"][number], "uniformMass" | "incompatibleTags">>;

function orientationText({ size, allowedOrientations }: Group) {
  const orientations = new Set(allowedOrientations);
  if (orientations.size === 6) return "Можно поворачивать на любую сторону";
  if (orientations.size === 2 && orientations.has("XYZ") && orientations.has("YXZ")) {
    return "Не кантовать. Можно поворачивать горизонтально";
  }
  if (orientations.size === 1 && orientations.has("XYZ")) return "Только исходное положение";
  if (orientations.size === 0) return "Допустимые положения не указаны";

  const sides = { X: "длина", Y: "ширина", Z: "высота" };
  const dimensions = size && { X: size.lengthMm, Y: size.widthMm, Z: size.heightMm };
  const positions = [...orientations].map(orientation => {
    const [length, width, height] = [...orientation] as (keyof typeof sides)[];
    return dimensions
      ? `${dimensions[length]} × ${dimensions[width]} × ${dimensions[height]} мм`
      : `${sides[length]} вдоль кузова, ${sides[width]} поперёк, ${sides[height]} по вертикали`;
  });
  const label = dimensions ? "Допустимые положения (длина × ширина × высота)" : "Допустимые положения";
  return `${label}: ${[...new Set(positions)].join("; ")}`;
}

export function cargoGroupConditions(group: Group) {
  const temperature = group.requiredTemperature;
  return [
    orientationText(group),
    group.stackable
      ? group.maxTopMassKg == null ? "Штабелирование разрешено, нагрузка сверху не указана"
        : `Штабелирование разрешено. Допустимая нагрузка сверху: ${formatDecimal(group.maxTopMassKg)} кг`
      : "Штабелирование запрещено",
    temperature && `Температура: от ${formatCelsius(temperature.minCelsius)} до ${formatCelsius(temperature.maxCelsius)} °C`,
    group.tags.length > 0 && `Условия: ${group.tags.join(", ")}`,
    !!group.incompatibleTags?.length && `Несовместимость: ${group.incompatibleTags.join(", ")}`,
    group.uniformMass === false && "Масса распределена неравномерно",
    !group.constraintsKnown && "Ограничения требуют уточнения",
  ].filter(Boolean).join(" · ");
}
