// Numbers travel as exact decimal text; JavaScript numbers are used only to compare with limits.
export const normalize = (value: string) => value.replace(/\s/g, "").replace(",", ".");

export function decimal(value: string, scale: number, min: number, max: number): string | undefined {
  const text = normalize(value);
  const match = /^-?\d{1,12}(?:\.(\d+))?$/.exec(text);
  return match && (match[1]?.length ?? 0) <= scale && Number(text) >= min && Number(text) <= max ? text : undefined;
}

export const integer = (value: string, min: number, max: number) => decimal(value, 0, min, max);

// A wire decimal prepared for editing: "250.500" becomes "250,5".
export const decimalInput = (value: string | null | undefined) =>
  value ? (value.includes(".") ? value.replace(/\.?0+$/, "") : value).replace(".", ",") : "";

export const splitTags = (value: string) => value.split(",").map(tag => tag.trim()).filter(Boolean);
