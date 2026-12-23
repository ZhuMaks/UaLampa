# UaLampa

Плагін для Lampa з бекендом на ASP.NET Core. Наразі це каркас: логіку позначено `TODO`.

## Структура

- `backend/UaLampa.Api` – API
  - `Models` – запит і результат
  - `Options` – налаштування джерел
  - `Services` – фільтр озвучки, проксі потоку
  - `Sources` – джерела відео
- `plugin/ualampa.js` – плагін для Lampa

## Запуск

Visual Studio: відкрити `UaLampa.sln` і натиснути F5. Або з консолі:

```
dotnet run --project backend/UaLampa.Api
```

або

```
docker compose up -d --build
```

Перевірка: http://localhost:5000/health
