using UaLampa.Api.Options;

namespace UaLampa.Api.Sources;

// Тут живуть конкретні джерела: один клас на сайт.
// Нове джерело = новий клас + запис у "Sources" в appsettings.json + реєстрація в Program.cs.

public class ExampleSource(HttpClient http, SourceOptions options) : ConfigurableDleSource(http, options);
