# Генерация клиента TypeScript

ValIO создаёт модели, функции HTTP-клиента и типы результатов из OpenAPI. Схемы проверки, константы значений по умолчанию и обёртки TanStack Query включаются независимо.

## Конфигурация

Задайте параметры генератора в `projects.<проект>.options`. Для клиента без сторонней библиотеки достаточно `"transports": ["fetch"]`. В этом примере клиент также проверяет данные с помощью Zod 4 и предоставляет функции для React Query.

```json
{
  "projects": {
    "Catalog": {
      "language": "TypeScript",
      "schema": "./catalog.openapi.json",
      "outputPath": "./src/generated",
      "generateModels": true,
      "generateEnums": true,
      "generateClients": true,
      "options": {
        "transports": ["fetch", "axios"],
        "validation": "zod4",
        "detailedValidation": true,
        "queryWrapper": "tanstack-react",
        "queryTransport": "fetch",
        "generateDefaultValues": true,
        "includeResponseHeaders": true
      }
    }
  }
}
```

Установите зависимости в приложении, которое импортирует клиент. Для этого примера нужны `axios`, `zod` с точкой входа `zod/v4` и `@tanstack/react-query`. Для проверки через Valibot или TypeBox установите соответственно `valibot` или `@sinclair/typebox`. Общие функции проверки из `runtime/constraints.ts` используют встроенный `BigInt`. В тестах генератора TypeScript компилируется с `target: ES2022`, `strict: true` и библиотеками DOM.

| Параметр | Назначение |
|---|---|
| `transports` | Одно имя или массив из `fetch`, `axios`, `ky`, `ofetch`, `got`, `undici`, `nextjs`, `solid`, `angular-rxjs`, `angular-promise`. По умолчанию используется Fetch |
| `validation` | `zod3`, `zod4`, `valibot` или `typebox`. Без настройки генератор обычно пропускает схемы. Сокращение `zod` выбирает Zod 3 |
| `detailedValidation` | Включает структурированные ошибки и функцию предварительной проверки. Если библиотека не указана, выбирает Zod 4 |
| `axiosDiagnostics` | Включает типизированные события вызова и исключения `ValioCallError` для Axios |
| `generateDefaultValues` | Включает экспорт явно заданных значений по умолчанию |
| `dateTimeAdapter` | Добавляет модели с `Dayjs` (`"dayjs"`) или `Date` (`"date"`) и двусторонние кодеки Zod 4.1+. По умолчанию `"none"` |
| `exactJsonNumbers` | Сохраняет десятичные и 64-битные числа через `lossless-json`. Требуется Zod 4 |
| `queryWrapper` | Для TanStack Query выберите `tanstack-react`, `tanstack-vue`, `tanstack-angular`, `tanstack-solid` или `tanstack-svelte` |
| `queryTransport` | Задаёт клиент для обёртки. Доступны `fetch`, `axios` и `ky`. По умолчанию берётся первый подходящий транспорт |
| `enumFormat` | Представление перечислений. По умолчанию `union`. Для TypeScript enum выберите `enum` |
| `uuidFormat` | `guid` проверяет каноническую запись UUID, `regex` использует общую регулярную маску, `string` оставляет строку без проверки UUID |
| `resultTypePrefix`, `resultTypeSuffix` | Префикс и суффикс объединения типов ответов. По умолчанию имя имеет вид `ListRowsResults` |
| `includeResponseHeaders` | Возвращает доступные заголовки в типизированных результатах Fetch, Axios и Next.js |
| `throwOnResponseParseError`, `emitResponseParseErrorHook` | Настраивают обработку ошибок разбора типизированного ответа на Fetch, Axios и Next.js |

Все перечисленные логические параметры по умолчанию выключены. [Описание опций](../src/ValIO.Generators.TypeScript/Options/TypeScriptOptionsDescriptor.cs) содержит допустимые сочетания и названия.

## Какие файлы получает приложение

При стандартной структуре файлы модели `Row` находятся в `models/row/`. Файл `row.ts` содержит тип и константы, а `row.schema.ts` содержит схему проверки. Для операции `listRows` каталог `api/listRows/` объединяет файлы параметров, результатов, транспортов и обёрток. Например, `listRows.fetch.ts` экспортирует функцию `listRows`, а `listRows.query.ts` экспортирует `getListRowsQueryOptions`. Доступные публичные символы также перечислены в сгенерированном `index.ts`.

Если у операции одна группа параметров пути, строки запроса или заголовков, её поля находятся прямо в `params`. При нескольких группах используйте `params.route`, `params.query` и `params.headers`. Тело всегда передаётся как `params.body` или `params.form`. Генератор может привести имя свойства к допустимому идентификатору TypeScript. В HTTP-запросе он использует исходное имя из OpenAPI. Например, свойство `Paging_Page` может соответствовать ключу `Paging.Page`.

### Присутствие и null

| Поле обязательно | Допускает null | Тип TypeScript | Схема Zod |
|---|---|---|---|
| Да | Нет | `value: T` | `schema` |
| Да | Да | `value: T \| null` | `schema.nullable()` |
| Нет | Нет | `value?: T` | `schema.optional()` |
| Нет | Да | `value?: T \| null` | `schema.nullable().optional()` |

`requestBody.required` управляет наличием самого тела. Обязательные поля внутри схемы проверяются, когда тело передано. В JSON явно переданные `null`, `0`, `false` и пустая строка различаются. Для параметров пути, запроса и заголовков отправляйте значения в соответствии с их способом сериализации. В них нет универсального представления JSON `null`.

## Экспорт правил и значений по умолчанию

Генератор экспортирует объект `as const` для каждой группы с объявленными ограничениями или форматом. При `generateDefaultValues: true` появляется отдельный объект `DefaultValues`, если в группе есть хотя бы один явный `default`. Объекты экспортируются и при отключённой проверке. Для каждой строки таблицы замените окончание `Constraints` на `DefaultValues`, чтобы получить имя соответствующей константы.

| Часть контракта | Пример обращения |
|---|---|
| Поле модели | `RowConstraints.price.multipleOf` |
| Корневая схема модели | `RowRootConstraints.value.minProperties` |
| Путь | `ListRowsRouteParamsConstraints.code.pattern` |
| Строка запроса | `ListRowsQueryParamsConstraints.offset.min` |
| Заголовок запроса | `ListRowsHeaderParamsConstraints.limit.max` |
| Тело запроса | `SaveAmountsBodyParamsConstraints.body.items.format` |
| Форма | `UploadFormParamsConstraints.form.maxProperties` |
| Тело ответа | `ListRowsResult200Constraints.body.uniqueItems` |
| Заголовки ответа | `ListRowsResult200HeadersConstraints["X-Count"].min` |

Значение `default` служит подсказкой для инициализации формы или вызова. Валидация сохраняет пропуск параметра. Обязательные параметры с `default` остаются обязательными. В константе сохраняются `false`, `0`, `""`, массивы, объекты и явный `null`. При отсутствии `default` поле пропускается. Для свойств JSON-объекта формы используйте константы его модели.

В примере операция имеет параметры пути и строки запроса. Приложение само выбирает, отправлять ли значения из документа.

```typescript
import { listRows } from "./generated/api/listRows/listRows.fetch"
import { ListRowsQueryParamsDefaultValues } from "./generated/api/listRows/listRows.params"

const route = { code: "A" }
const fromServer = await listRows({ route })
const fromContract = await listRows({
  route,
  query: { ...ListRowsQueryParamsDefaultValues, enabled: false }
})
```

В TanStack Query передавайте ту же структуру в `getListRowsQueryOptions(params)`. Ключ учитывает путь и параметры запроса. Ключ запроса с отсутствующим `offset` может отличаться от ключа запроса с явным `offset: 0`. Заголовки авторизации в ключ не копируются. Разделяйте кеши разных пользовательских сессий на уровне приложения.

## Что проверяет схема

- Числовые правила `min` и `max` включают границу, `exclusiveMin` и `exclusiveMax` исключают её. Для кратности `multipleOf` используется десятичное представление. Значение `0.3` кратно `0.1`, а `0.30000000000000004` отклоняется. Рядом с `multipleOf` экспортируется строка `multipleOfExact`. Для непредставимых без округления границ есть соответствующая строка, например `minExact`.
- Форматы целых чисел определяют диапазон. В обычном режиме для `int64` и `uint64` валидаторы ограничены безопасным диапазоном JS `number`. Для всего диапазона используйте точные числа.
- `minLength` и `maxLength` считают кодовые точки Unicode. Символ `😀` занимает одну позицию. Составной символ с отдельным комбинируемым знаком может занимать две. `pattern` использует регулярные выражения ECMAScript с флагом `u` и поддерживает старые маски, допустимые только без этого флага.
- `minItems` и `maxItems` относятся к массиву. При `uniqueItems: true` объекты с одинаковыми полями в разном порядке считаются равными. Ограничения элементов хранятся в `items`, значений словаря в `additionalProperties`. Для объектов действуют `minProperties` и `maxProperties`.
- Даты, время и UUID сохраняются как строки. Поддерживаемые проверки строк включают `date`, `date-time`, `time`, `uuid`, `email`, `uri`, `hostname`, `ipv4`, `ipv6` и `duration`. Пользовательский формат остаётся в метаданных. Его предметную семантику проверяет приложение.
- Модели и тела ответов требуют правильные JSON-типы. Zod принимает для числового параметра также десятичную строку, если преобразование сохраняет её числовое значение. Пустая строка, пробелы, массив и `false` не превращаются в ноль. Логические параметры допускают строки `"true"` и `"false"`.

Для `allOf` проверяются составляющие схемы и локальные уточнения. Для `oneOf` подходит ровно одна альтернатива. Если базовые интерфейсы расходятся в обязательности или ограничениях поля, генератор сохраняет пересечение типов. Локальные поля продолжают действовать. Несовместимые типы поля дают невозможное значение, поэтому сам контракт должен оставаться выполнимым.

### Представление перечислений

Профиль `enumFormat` по умолчанию использует `union` из строковых или числовых литералов. `enum` создаёт перечисление TypeScript с явно заданными значениями. `constObject` создаёт объект `as const` и одноимённый тип значений. Кортеж `FlavorValues` и проверка `isFlavor` доступны во всех трёх случаях. Для чисел сохраняется исходный знак, для строк — пробелы. Обратные ключи числового перечисления в список допустимых значений не попадают.

## Работа со временем в приложении

Транспортная модель и её схема всегда работают с исходными строками. Выбирайте провайдеры независимо для сопутствующих типов и [двунаправленных кодеков Zod](https://zod.dev/codecs). При включении адаптера нужен Zod 4.1 или новее. Если `validation` не задан, ValIO выбирает `zod4`. Несовместимый явно заданный провайдер вызывает ошибку конфигурации.

| Параметр | Вариант | Тип в приложении |
|---|---|---|
| `dateTimeAdapter` | `date` | Встроенный `Date` |
| `dateTimeAdapter` | `dayjs` | `Dayjs` из `dayjs` |
| `dateTimeAdapter` | `luxon` | `DateTime` из `luxon`, типы из `@types/luxon` |
| `dateTimeAdapter` | `temporal` | `Temporal.Instant` |
| `calendarAdapter` | `temporal` | `Temporal.PlainDate` и `Temporal.PlainTime` |
| `durationAdapter` | `temporal` | `Temporal.Duration` |

Все параметры по умолчанию равны `none`. Для вариантов Temporal установите пакет `@js-temporal/polyfill`. Следующий профиль оставляет время на циферблате независимым от часового пояса компьютера и использует Day.js для моментов времени.

```json
{
  "transports": ["axios"],
  "validation": "zod4",
  "dateTimeAdapter": "dayjs",
  "calendarAdapter": "temporal",
  "durationAdapter": "temporal"
}
```

Опция находится в `projects.<проект>.options`. При пропуске `validation` выбирается `zod4`. Если задать другую библиотеку явно, генерация остановится с описанием несовместимости. Включите `generateModels`, чтобы у кодеков были исходные определения.

Для `Event` с обязательным `startsAt` формата `date-time` генератор добавит `models/event/event.time.ts`. Кодек проверяет объект на входе и на выходе. После проверки Zod возвращает в `issues[].path` путь к ошибочному полю, включая имена вложенных объектов и индексы массива.

```ts
import { z } from "zod/v4";
import type { Event } from "./sdk/models/event/event";
import { EventTimeCodec, type EventWithTime } from "./sdk/models/event/event.time";

function postpone(wire: Event): Event {
  const event: EventWithTime = EventTimeCodec.parse(wire);
  return z.encode(EventTimeCodec, { ...event, startsAt: event.startsAt.add(15, "minute") });
}
```

У кода, принимающего произвольный JSON, используйте `EventTimeCodec.safeParse(value)` и проверяйте `success`. Для обратной проверки без исключения используйте `z.safeEncode(EventTimeCodec, event)`. В HTTP-клиент передавайте результат преобразования в `Event`. При ошибке оригинал остаётся доступен для повторной сверки. Один момент можно обработать отдельно через `parseValioDateTime`, `formatValioDateTime` и `isValioInstant` из `runtime/date-time-adapter`, без загрузки схем Zod.

- Модели создаются для прямых полей и родительских моделей, включая массивы, значения словарей и рекурсивные ссылки. У остальных типов остаётся исходная схема. Сохраняются различия между пропущенным полем и `null`.
- Для `date-time` обязательны корректная дата, секунды и часовой пояс. Високосную секунду `:60` адаптеры не представляют. Для неизменённого экземпляра кодек восстанавливает исходное смещение и дробь. Для нового экземпляра использует UTC. У `Date`, Day.js и Luxon точность вычислений миллисекундная. У `Temporal.Instant` она доходит до наносекунд.
- Для `date` и `time` без `calendarAdapter` сохраняется строка. Время с включённым адаптером требует секунды и может содержать смещение. Новый `PlainTime` не имеет часового пояса. Сохраняйте исходную строку при передаче между процессами, если необходимо восстановить форму записи.
- Для `format: duration` используйте `valioDurationCodec`. Поддерживаются неотрицательные целые единицы, например `P1Y2M3DT4H5M6S`, либо недели отдельно, например `P2W`. Дробные секунды, отрицательные значения и сочетание недель с днями отклоняются. Кодек проверяет диапазон Temporal в обе стороны. Поля `timespan` и `time-span` остаются строками.
- `safeParse` и `z.safeEncode` возвращают путь к неподходящему полю. При изменении значения исходные ограничения строки, включая `pattern`, продолжают действовать. Перед сохранением используйте кодек, чтобы не потерять смещение и остаток дроби.


## Точные числа JSON

Включите `"validation": "zod4"` и `"exactJsonNumbers": true`, затем добавьте зависимость `lossless-json`. Клиенты Fetch, Axios и Next.js разбирают исходный JSON до преобразования в JavaScript `number`. Поля `number/decimal`, `integer/int64` и `integer/uint64` получают тип `LosslessNumber`. Обычные целые и дробные значения сохраняют тип `number`.

```typescript
import { LosslessNumber } from "lossless-json"

const revision = new LosslessNumber("9007199254740993")
const amount = new LosslessNumber("0.100000000000000001")
```

Создавайте такие значения из исходной строки. Преобразование уже округлённого `number` не восстановит потерянные цифры. Для отображения и передачи через границу серверного и клиентского кода используйте `.toString()`. В JSON клиент отправляет числовые токены без кавычек, в пути, строке запроса и заголовках поддерживаются отдельные числа и их массивы.

Сочетание с `generateDefaultValues` сохраняет точные типы и в экспортированных значениях, включая массивы и словари. Режим требует явных числовых форматов. Он исключает автоматически создаваемые mock-обработчики, числовые перечисления с 64-битными значениями, точные числа в телах вне JSON и совмещение точного JSON с бинарным ответом в одной операции Axios.

## Тела запросов и ответов

Для JSON используйте типизированное значение `body`. Генератор распознаёт типы с суффиксом `+json`, регистр имени и параметр `charset` не влияют на выбор кодировки тела.

Для запроса и ответа `text/plain` без схемы клиент использует `string`. Текст передаётся без JSON-кавычек. Для `application/octet-stream` без схемы или с простой строкой без формата клиент принимает и возвращает `Blob`, как при явном `format: binary`. Массив байтов представлен типом `Uint8Array`. Если передать срез массива, в запрос попадут только байты среза. Пропущенное необязательное тело не отправляется.

Для `multipart/form-data` и `application/x-www-form-urlencoded` передайте поля в `form`. Повторяющиеся поля массива сохраняют порядок. При отправке `FormData` позвольте HTTP-клиенту выбрать разделитель частей.

Если в операции описан хотя бы один ответ с телом, результат содержит `status`, `body`, `isSuccessful` и `isFailed`. Проверяйте статус перед обращением к полям конкретной модели. Документированный успешный ответ без тела сохраняет `body: undefined`. Операции без тел ответов возвращают `Promise<void>` в асинхронных клиентах. В Angular RxJS результат доступен через Observable.

`includeResponseHeaders` добавляет `result.headers` в результаты Axios, Fetch и Next.js. Имена в полученной карте приведены к нижнему регистру, значения представлены строками. Например, `result.headers?.location` может вернуть адрес ресурса. Axios соединяет массивы через запятую с пробелом. Браузер может скрыть часть полей из-за CORS. Отсутствующий заголовок имеет значение `undefined`. Константы с описанием схем заголовков ответа сохраняют исходные имена из OpenAPI.

Можно передать собственный `AxiosInstance` после аргумента `signal`. Без него применяется настроенный экземпляр `axios.customInstancePath` и `axios.customInstanceName`, если он задан.

## Диагностика

При `detailedValidation: true` функция вида `validateListRowsRequest(params)` проверяет аргументы до отправки. Ошибка `ValioValidationError` содержит `operationId`, этап `request` или `response`, статус и массив `issues`. До получения ответа статус равен нулю. Каждая проблема указывает путь и код, например `request.query.offset` и `MINIMUM`. Для строк поле `size` считает кодовые точки. В диагностике заголовков скрываются значения и размеры.

У Axios, Fetch и Next.js параметр `throwOnResponseParseError` включает исключение `ValioResponseParseError` при ошибке разбора типизированного HTTP-ответа с ошибкой. Некорректный успешный ответ по умолчанию отклоняется. При `emitResponseParseErrorHook: true` можно задать синхронный обработчик в параметрах запроса.

```typescript
const result = await getReport({
  onResponseParseError({ error }) {
    reportParseFailure({
      operation: error.operationId,
      status: error.status,
      phase: error.phase
    })
    return "throw"
  }
})
```

Возврат `undefined` оставляет настроенное поведение, `"throw"` отклоняет вызов, `"return-undefined"` возвращает неуспешный результат с исходным статусом и `body: undefined`. Исключение из самого обработчика сохраняет исходную ошибку и политику. Обработчик получает исходные данные транспорта, которые могут содержать приватную информацию. Выбирайте для телеметрии только необходимые поля. Отмена запроса и сетевые ошибки обрабатываются транспортом отдельно.

### Диагностика HTTP и SignalR

Включите `transportDiagnostics` для всех выбранных транспортов. Поддерживаются `axios`, `fetch`, `nextjs`, `solid`, `ky`, `ofetch`, `got`, `undici` и оба варианта Angular HttpClient. Старый флаг `axiosDiagnostics` по-прежнему включает только Axios. Для типизированного отказа парсинга включите `throwOnResponseParseError`. Для проверки моделей задайте `validation`.

При `transportOpenTelemetry: true` генератор добавляет адаптер из `runtime/http-telemetry` и зависимость от `@opentelemetry/api`. Callback `onValioDiagnostic` заменяет стандартный обработчик конкретного вызова. Передайте событие в `createValioHttpTelemetry()` через один общий экземпляр, если нужно совместить журнал приложения и метрики. Обёртка не включает повтор и не устанавливает глобальные интерцепторы.

Импортируйте `ValioCallError`, `ValioCallDiagnostic`, `ValioCallFailure` и `ValioCallOptions` из сгенерированного `index.ts`. При необходимости выбрать хук React без TanStack Query задайте `queryWrapper: "swr"` и [параметры SWR](SWR.md). У [SignalR](SIGNALR_GENERATION.md) свои настройки валидации, адаптеров состояния и наблюдения.

```typescript
const options: ValioCallOptions = {
  onValioDiagnostic(event) {
    report(event)
  }
}
try {
  const result = await getReport(options)
  if (result.isFailed) handleHttpFailure(result)
} catch (error) {
  if (error instanceof ValioCallError && error.diagnostic.code === "cancelled") return
  throw error
}
```

Событие содержит `operationId`, метод, шаблон пути из OpenAPI, `stage` и `code`. После получения ответа доступен `status`. Идентификаторы `requestId` и `responseId` допускают UUID, `traceId` допускает 32 шестнадцатеричные цифры. Нулевые идентификаторы пропускаются. SDK читает заголовки корреляции и дополняет их одноимёнными полями верхнего уровня разобранного JSON. Данные не проходят прикладную проверку соответствия операции и служат только для диагностики.

| Этап | Коды |
|---|---|
| Проверка аргументов и сериализация | `request_validation_failed`, `request_serialization_failed` |
| Интерцепторы Axios | `request_interceptor_failed`, `response_interceptor_failed` |
| Передача адаптеру и транспорт | `request_sent`, `transport_failed`, `timeout`, `cancelled` |
| Получение и обработка ответа | `response_received`, `response_receive_failed`, `response_processing_failed` |
| HTTP-отказ, разбор JSON и проверка схемы | `http_error`, `invalid_json`, `response_validation_failed` |

События `request_sent` и `response_received` отмечают границы вызова адаптера. Повторы через интерцепторы Axios остаются под управлением клиента. Если интерцептор заменяет адаптер или массив преобразований целиком, он может удалить соответствующую точку наблюдения. При обычном ответе с HTTP-отказом сохраняется типизированный результат. Обработчик `onResponseParseError` по-прежнему управляет разбором. Наблюдатель `onValioDiagnostic` получает только неизменяемые метаданные.

Если сервер передал `Retry-After`, в диагностике транспорта доступна рассчитанная пауза `retryAfterSeconds` даже при некорректном JSON. Для HTTP-даты SDK по возможности берёт за начало время из `Date`. Неверное значение заголовка не добавляет паузу. Заголовки целиком в диагностику не попадают. Решение о повторе зависит от операции и её идемпотентности.

Функция `valioRetryAfterSeconds(after, date?)` применяет те же правила для ответов, полученных другим клиентом. `attempt` содержит номер наблюдаемой отправки, `elapsedMs` отсчитывается от входа в операцию. [Подробности по транспортам](TRANSPORT_DIAGNOSTICS.md).

Для журналирования используйте только событие или `error.diagnostic`. Свойство `cause` сохраняет исходное исключение для локального разбора и может содержать конфиденциальные данные. При `detailedValidation` в него попадает структурированная ошибка валидации.

## Проверки

- [DateTimeAdapterTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/DateTimeAdapterTests.cs) компилирует оба профиля SDK, проверяет рекурсивные модели, пропущенные поля, ограничения, сохранение смещения и точной дроби при обратном преобразовании.
- [AxiosDiagnosticsRuntimeTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/AxiosDiagnosticsRuntimeTests.cs) проверяет типы событий, интерцепторы, повтор, исключения и фильтрацию данных с Axios и Zod 4.

- [ZodWireRulesTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/ZodWireRulesTests.cs) охватывает предварительную проверку, React Query, экспорт правил, точность и передачу значений в Fetch.
- [ValibotConstraintsTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/ValibotConstraintsTests.cs) и [TypeBoxConstraintTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/TypeBoxConstraintTests.cs) проверяют формы, запросы и ответы с настоящими библиотеками.
- [ExactJsonNumbersTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/ExactJsonNumbersTests.cs) проверяет передачу чисел клиентами Fetch, Axios и Next.js.
- [RawBodyTransportTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/RawBodyTransportTests.cs) и [RawNativePayloadTests](../tests/ValIO.Generators.TypeScript.Tests/Integration/RawNativePayloadTests.cs) проверяют передачу текста и байтов в обоих направлениях на границе с HTTP-клиентами.
- Для тестов категории `NodeIntegration` задайте `VALIO_VALIDATOR_NODE_MODULES` с путём к каталогу зависимостей из [Runtime/package.json](../tests/ValIO.Generators.TypeScript.Tests/Runtime/package.json). Без этого параметра проверки с Node пропускаются.
