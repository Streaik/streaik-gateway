using Scalar.AspNetCore;
using Streaik.Gateway;
using Streaik.Gateway.Sample;
using Streaik.Windows.Hosting;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.AddLoopbackHost(defaultPort: 5000);

LocalProviderHeaders headers;
try
{
    headers = LocalProviderHeaders.Load(builder.Configuration["Local:ProviderHeadersFile"]);
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

builder.Services.AddHeaderAuthProviders(builder.Configuration);
builder.Services.AddOpenApi(GatewayOpenApi.Configure);
builder.Services.AddOpenApi(GatewayCapabilityOpenApi.DocumentName, GatewayCapabilityOpenApi.Configure);
builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true);

var app = builder.Build();
app.UseLoopbackHost();
app.Use((context, next) =>
{
    headers.Apply(context.Request.Headers);
    return next(context);
});
app.MapGet("/healthz", () => Results.Ok()).ExcludeFromDescription();
app.MapStreaikGateway();
app.MapStreaikGatewayMcp();
app.MapOpenApi();
app.MapScalarApiReference(options => options
    .AddDocument("v1", "By API family", isDefault: true)
    .AddDocument(GatewayCapabilityOpenApi.DocumentName, "By capability"));
await app.RunAsync();
return 0;
