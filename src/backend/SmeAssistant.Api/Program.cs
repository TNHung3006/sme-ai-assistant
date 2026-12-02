using SmeAssistant.Api.Stubs;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDefaultModuleStubs();

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = "SmeAssistant.Api"
}));

app.Run();

public partial class Program;
