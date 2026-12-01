using Cinema.Api.Filters;
using Cinema.Application.MappingConfig;
using Cinema.Application.Options;
using Cinema.Infrastructure.Persistence;
using Cinema.Infrastructure.Persistence.Seed;
using Cinema.Shared.Resources;
using Cinema.Shared.Results;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace Cinema.Api.Extensions;

public static class ApiStartupExtensions
{
    public static IServiceCollection AddApiControllers(this IServiceCollection services)
    {
        services
            .AddControllers(options =>
            {
                options.Filters.Add<ApiResponseFilter>();
                options.Filters.Add<ValidationActionFilter>();
            })
            .AddJsonOptions(options => options.JsonSerializerOptions.AddCinemaConverters());

        services.AddValidatorsFromAssembly(typeof(MapsterConfig).Assembly);

        services.Configure<ApiBehaviorOptions>(options =>
        {
            options.InvalidModelStateResponseFactory = context =>
            {
                var errors = context
                    .ModelState.Where(kv => kv.Value?.Errors.Count > 0)
                    .ToDictionary(
                        kv => char.ToLowerInvariant(kv.Key[0]) + kv.Key[1..],
                        kv => kv.Value!.Errors.Select(e => e.ErrorMessage).ToArray()
                    );

                return new BadRequestObjectResult(
                    ApiResponse.ErrorResponse(Messages.Common_InvalidData, errors)
                );
            };
        });

        services.AddMapsterConfig();

        return services;
    }

    public static WebApplicationBuilder AddApiLogging(this WebApplicationBuilder builder)
    {
        builder.Host.UseSerilog(
            (context, services, loggerConfig) =>
                loggerConfig
                    .ReadFrom.Configuration(context.Configuration)
                    .Enrich.FromLogContext()
                    .WriteTo.Console()
                    .WriteTo.File("logs/perfo-.log", rollingInterval: RollingInterval.Day)
        );
        return builder;
    }

    public static WebApplicationBuilder UsePortFromEnvironment(this WebApplicationBuilder builder)
    {
        var port = Environment.GetEnvironmentVariable("PORT");
        if (!string.IsNullOrWhiteSpace(port))
            builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        return builder;
    }

    public static WebApplicationBuilder ValidateProductionOptions(
        this WebApplicationBuilder builder
    )
    {
        if (!builder.Environment.IsProduction())
            return builder;

        var configuration = builder.Configuration;
        var productionErrors = ProductionOptionsValidator.Validate(
            configuration.BindSection<AppUrlOptions>(AppUrlOptions.SectionName),
            configuration.BindSection<JwtOptions>(JwtOptions.SectionName),
            configuration.GetCorsOrigins(),
            configuration.BindSection<VnPayOptions>(VnPayOptions.SectionName),
            configuration.BindSection<MomoOptions>(MomoOptions.SectionName),
            configuration.BindSection<StripeOptions>(StripeOptions.SectionName),
            configuration.BindSection<BrandOptions>(BrandOptions.SectionName)
        );
        if (productionErrors.Count > 0)
            throw new InvalidOperationException(
                Messages.Config_ProductionInvalid
                    + string.Concat(productionErrors.Select(e => $"\n- {e}"))
            );

        return builder;
    }

    /// <summary>
    /// Chạy migration đồng bộ (nhanh) trước khi nhận request. Seed dữ liệu demo rất chậm
    /// (hàng trăm lệnh tới DB từ xa) nên được chạy nền SAU khi server đã bind port,
    /// tránh việc Render báo "No open ports detected" và kill/restart instance.
    /// </summary>
    public static async Task MigrateAndSeedAsync(this WebApplication app)
    {
        if (!app.Configuration.GetValue("RunMigrationsOnStartup", true))
            return;

        try
        {
            using var scope = app.Services.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await dbContext.Database.MigrateAsync();
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Lỗi trong quá trình Database Migration khi khởi động.");
            throw;
        }

        var seedEnabled =
            app.Configuration.GetValue<bool?>("Seed:Enabled") ?? app.Environment.IsDevelopment();
        if (!seedEnabled)
        {
            app.Logger.LogInformation("Seed data is disabled (Seed:Enabled).");
            return;
        }

        app.Lifetime.ApplicationStarted.Register(() =>
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = app.Services.CreateScope();
                    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await DbInitializer.SeedAsync(
                        dbContext,
                        app.Logger,
                        app.Lifetime.ApplicationStopping
                    );
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    // Seed lỗi không được làm sập API đang phục vụ.
                    app.Logger.LogError(ex, "Lỗi trong quá trình Seeding (chạy nền).");
                }
            })
        );
    }
}
