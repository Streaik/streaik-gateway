using Scalar.AspNetCore;
using Streaik.Gateway;
using Streaik.Gateway.Sample;

var builder = WebApplication.CreateBuilder(args);


builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(230);
    o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(230);
    o.Limits.MaxRequestBodySize = null;
});

if (builder.Environment.IsDevelopment())
    builder.WebHost.ConfigureKestrel(options =>
        options.ListenLocalhost(5079));

builder.Services.AddHeaderAuthProviders(builder.Configuration);

builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
           .AllowAnyHeader()
           .AllowAnyOrigin()
           .AllowAnyMethod()
           .WithExposedHeaders("WWW-Authenticate", GatewayRetryHeaders.ShouldRetry, GatewayRetryHeaders.After,
                GatewayRetryHeaders.AfterMilliseconds, GatewayRetryHeaders.Checkpoint, "X-Sample-Rate")));

builder.Services.AddOpenApi(GatewayOpenApi.Configure);
builder.Services.AddOpenApi(GatewayCapabilityOpenApi.DocumentName, GatewayCapabilityOpenApi.Configure);

builder.Services.AddStreaikGatewayMcp(builder.Configuration, headerAuth: true);
var app = builder.Build();
app.UseCors();
app.MapStreaikGateway();
app.MapStreaikGatewayMcp();
app.MapOpenApi();
app.MapScalarApiReference(options => options
    .AddDocument("v1", "By family", isDefault: true)
    .AddDocument(GatewayCapabilityOpenApi.DocumentName, "By capability"));
app.Run();
