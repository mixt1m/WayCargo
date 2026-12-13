# Подключение frontend к API WayCargo

## Спецификация и TypeScript

Приложение F00 использует зафиксированный генератор из `frontend/`. Выполните `npm ci`, затем `npm run generate:api -- https://localhost:7010/openapi/v1.json`. Для локального файла передайте его путь вместо URL. CI сверяет результат генерации с сохранёнными декларациями. [Запуск и архитектура frontend](../frontend/architecture.md)

Запустите Migrator и API из SDK по HTTPS-профилю Development. Используйте доверенный локальный сертификат. Получите OpenAPI 3.1 и типы следующим образом.

```powershell
curl.exe --fail --silent --show-error https://localhost:7010/openapi/v1.json -o waycargo-v1.json
npx --yes openapi-typescript@7.13.0 waycargo-v1.json -o waycargo-v1.d.ts
```

Для будущего frontend используйте `openapi-fetch` с импортированным типом `paths`, а версию клиента и зависимости зафиксируйте в lock-файле приложения. Базовый URL клиенту передавайте без `/api/v1`, поскольку префикс включён в сгенерированные пути. Для одноразовой генерации нужен Node.js 22 или совместимый. CI выгружает спецификацию реального API из отдельного тестового Compose и проверяет генерацию. [openapi-typescript](https://openapi-ts.dev/cli) · [openapi-fetch](https://openapi-ts.dev/openapi-fetch/)

```ts
import createClient from "openapi-fetch";
import type { paths } from "./waycargo-v1";

const api = createClient<paths>({ baseUrl: window.location.origin });

const result = await api.GET("/api/v1/orders/{id}/timeline", {
  headers: { Authorization: `Bearer ${accessToken}` },
  params: { path: { id: orderId } },
});
```

## Авторизация и запросы

- `POST /api/v1/auth/register` возвращает 202. Затем интерфейс принимает ссылку из письма и передаёт `userId` и `token` в `POST /api/v1/auth/verify-email`. Для ссылки сброса пароля применяется тот же порядок. Администратор передаёт TOTP как `mfaCode` при входе.
- Храните access JWT в памяти и передавайте `Authorization: Bearer …`. При входе и обновлении сессии браузер получает Secure HttpOnly refresh cookie в области `/api/v1/auth` и отдельную читаемую CSRF cookie. Сессии рассчитаны на HTTPS и same-site. Для отдельного разрешённого origin используйте `credentials: "include"`. Frontend должен иметь доступ к CSRF cookie на своём хосте, поэтому предпочтителен общий HTTPS-origin. Для `refresh` и `logout` отправляйте значение `wc-csrf` в `X-CSRF-Token`, а cookies передаст браузер. Сериализуйте refresh между параллельными запросами. Повтор уже использованного refresh-токена отзывает семейство.
- Отправляйте `Idempotency-Key` там, где он указан. При сетевом сбое повторяйте ту же команду с тем же ключом, телом и `If-Match`. Для новой команды создавайте новый ключ. Используйте сильный ETag из ответа. При 412 перечитайте состояние и предложите пользователю заново подтвердить изменение. При 428 добавьте обязательный `If-Match`. 409 сообщает о конфликте бизнес-состояния.
- Списки продолжаются по непрозрачному `nextCursor`. Передавайте его без преобразований в `cursor` того же представления с теми же фильтрами. Размер страницы ограничен сотней записей. `GET /api/v1/cargo/published/summary` доступен перевозчику и отдаёт компактные карточки для каталога. `GET /api/v1/orders/{id}/timeline` отдаёт состояние, время и версию перехода участнику заказа. Для подробностей используйте полные страницы Cargo и Orders, в том числе `/orders/{id}/history` для причины перехода и доступного администратору автора.
- При открытии груза в каталоге или в актуальной рекомендации вызывайте `GET /api/v1/cargo/{id}/published-details`. В ответе `cargo` содержит характеристики, цену и окна. В `pickup` и `delivery` приходят сохранённые `displayAddress`, `location` в WGS84 и `timeZoneId`. `shipperDisplayName` — имя из Identity или `null`. При 404 закройте доступ к данным, ранее показанным для груза. `GET /api/v1/cargo/{id}` по-прежнему возвращает вид владельца или краткую карточку перевозчика.
- Контакт второй стороны приходит в `GET /api/v1/orders/{id}`. Например, для Confirmed это `"contact":{"displayName":"Тестовый отправитель","phone":null,"email":"shipper@waycargo.test"}`. После Closed и Cancelled имя доступно, а телефон и email равны `null`. Подробности груза и заказа используют `Cache-Control: private, no-store`. Держите их в памяти страницы и очищайте при отказе доступа.
- Бизнес-ошибки читаются из `application/problem+json`. Используйте `code` для локализованного сообщения, `errors` для полей, `traceId` для диагностики, `Retry-After` при его наличии. Для UUID и UTC времени используйте строки. В WireJson `long` и `decimal` передаются строками. Сумма Money — строка с двумя знаками после точки и валюта `RUB`. Обычные 32-битные счётчики и координаты передаются JSON-числами.

## Фоновые задания, документы и GPS

- В `POST /api/v1/trips` и `PATCH /api/v1/trips/{id}` передавайте `searchRadiusKm` целым JSON-числом от 1 до 500. При пропуске поля создание использует 25 км, редактирование сохраняет текущий радиус. В ответе радиус находится в `input.searchRadiusKm`. Значение вне диапазона возвращает 422 `InvalidInput`, дробь, строка и `null` возвращают 400 `BadRequest`.
- `PATCH /api/v1/trips/{id}/search-radius` принимает, например, `{"searchRadiusKm":100}` и обязательный `If-Match`. Операция доступна владельцу в Draft, Planned и Active, включая рейсы с обязательствами. Ответ 200 содержит рейс и ETag. Повтор текущего значения с актуальным ETag сохраняет версию. После изменения старое задание подбора становится неактуальным.

- При запуске Matching сохраняйте `Location` из ответа 202. Опрашивайте этот ресурс с ограниченной частотой. Статусы — `Queued`, `Running`, `Partial`, `Completed`, `Cancelled`, `Failed`. Для `Partial` учитывайте причину и доступное продолжение. При отображении рекомендации используйте рассчитанные сервером изменения маршрута, времени, вместимости и экономики. Сервер повторно проверяет условия при отправке и принятии отклика.
- Детали рекомендации возвращают `cargoVersion`. Перед показом точных адресов в расчёте сравните её с `cargo.version` из защищённых деталей груза. При расхождении предложите новый поиск. Запрос подробностей просроченной рекомендации возвращает 404.
- `POST /api/v1/documents` принимает `multipart/form-data` с `purpose`, `subjectId` и `file`. Границу multipart выставляет браузер при использовании `FormData`. Запрашивайте `/api/v1/documents/{id}/download-url` непосредственно перед скачиванием. Используйте возвращённые `url` и `expiresAt`, открывайте подписанный URL без JWT. Новый URL запрашивается через API после истечения срока.
- Tracking подключается к `/hubs/tracking` по HTTPS/WSS. Используйте `accessTokenFactory` для текущего JWT. `WatchOrder(orderId)` — поток SignalR. При разрыве восстановите соединение и подпишитесь заново, пока Orders подтверждает доступ. Для начального снимка используйте `GET /api/v1/orders/{orderId}/tracking/latest`. Завершите подписку и уберите GPS с экрана при отзыве доступа. Ссылки с `access_token` и подписанные S3 URL содержат секреты с ограниченным сроком действия. Исключите их из аналитики и журналов браузера и прокси.
