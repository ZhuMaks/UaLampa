using UaLampa.Api.Options;
using UaLampa.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));
builder.Services.Configure<List<SourceOptions>>(builder.Configuration.GetSection("Sources"));
builder.Services.AddSingleton<UkrainianAudioFilter>();
builder.Services.AddSingleton<StreamProxyHelper>();

// TODO: зареєструвати джерела (IVideoSource)

var app = builder.Build();

app.UseCors();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// TODO: ендпоінти пошуку та проксі

app.Run();
