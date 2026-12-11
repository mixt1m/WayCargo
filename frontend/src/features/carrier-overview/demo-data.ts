export const trips = [
  { id: "РС-1042", from: "Москва", to: "Казань", vehicle: "MAN TGX", plate: "А 214 МК 77", arrival: "11 дек, 18:40", status: "В пути", tone: "success", load: 78, mass: "15 600 / 20 000 кг" },
  { id: "РС-1048", from: "Тверь", to: "Санкт-Петербург", vehicle: "Volvo FH", plate: "В 806 ОТ 69", arrival: "12 дек, 09:15", status: "В пути", tone: "success", load: 52, mass: "10 400 / 20 000 кг" },
  { id: "РС-1051", from: "Нижний Новгород", to: "Самара", vehicle: "КамАЗ 54901", plate: "К 315 РО 52", arrival: "12 дек, 15:30", status: "Запланирован", tone: "accent", load: 34, mass: "6 800 / 20 000 кг" },
] as const;

export const recommendations = [
  { id: "ГР-211", title: "Упаковка на палетах", route: "Владимир → Чебоксары", rate: "24800.00", detour: "18", mass: "1 240", volume: "6,8", trip: "РС-1042" },
  { id: "ГР-218", title: "Комплектующие", route: "Великий Новгород → Тосно", rate: "18500.00", detour: "24", mass: "860", volume: "4,2", trip: "РС-1048" },
] as const;
