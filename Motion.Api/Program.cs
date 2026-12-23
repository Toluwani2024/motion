using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Motion.Api.Data;
using Motion.Api.Hubs;
using Motion.Api.Services;

var builder = WebApplication.CreateBuilder(args);

// Requests bigger than 16 KB are refused (nobody needs more to create a night)
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16 * 1024);

// Database
builder.Services.AddDbContext<MotionDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

// Guest tokens
var jwtKey = builder.Configuration["Jwt:Key"]
    ?? throw new InvalidOperationException("Jwt:Key is missing. Run: dotnet user-secrets set \"Jwt:Key\" \"<random value>\"");

builder.Services.AddSingleton<GuestTokenService>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidateAudience = true,
            ValidAudience = builder.Configuration["Jwt:Audience"],
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            ValidateLifetime = true
        };

        // Live connections send the token in the address, not in a header
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var token = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) &&
                    context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                {
                    context.Token = token;
                }
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();

// Limits against spam. Loose while developing, strict in production.
// Each one can be overridden, for example: RateLimits__CreatePerHour=3 dotnet run
var isDev = builder.Environment.IsDevelopment();
var createPerHour = builder.Configuration.GetValue<int?>("RateLimits:CreatePerHour") ?? (isDev ? 200 : 10);
var joinPerMinute = builder.Configuration.GetValue<int?>("RateLimits:JoinPerMinute") ?? (isDev ? 300 : 30);
var perMinute     = builder.Configuration.GetValue<int?>("RateLimits:PerMinute")     ?? 120;

static string Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsync(
            "{\"error\":\"Too many requests. Please wait a moment and try again.\"}", ct);
    };

    // Everyone: counted per person (their token), or per IP address if they have none
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        var who = ctx.User.FindFirst("sub")?.Value
                  ?? ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                  ?? Ip(ctx);
        return RateLimitPartition.GetFixedWindowLimiter(who, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = perMinute,
            Window = TimeSpan.FromMinutes(1)
        });
    });

    // Creating nights: per IP address, per hour
    o.AddPolicy("create-night", ctx => RateLimitPartition.GetFixedWindowLimiter(
        Ip(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = createPerHour,
            Window = TimeSpan.FromHours(1)
        }));

    // Joining: per IP address, per minute (makes guessing share codes pointless)
    o.AddPolicy("join-night", ctx => RateLimitPartition.GetFixedWindowLimiter(
        Ip(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = joinPerMinute,
            Window = TimeSpan.FromMinutes(1)
        }));
});

// Which web pages may talk to this API. Override with Cors__Origins__0=https://your-site.com
var allowedOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>()
                     ?? new[] { "http://localhost:5173" };
builder.Services.AddCors(o => o.AddPolicy("web", p => p
    .WithOrigins(allowedOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .AllowCredentials()));   // needed for live connections from the browser

// Live updates, and the job that ends and cleans up old nights
builder.Services.AddSignalR();
builder.Services.AddHostedService<NightCleanupService>();

builder.Services.AddControllers();
builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors("web");          // before everything else that can answer, so even refusals carry CORS headers
app.UseAuthentication();   // must come before the rate limiter, so it can see who is calling
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
app.MapHub<NightHub>("/hubs/night");

app.Run();























// using System.Security.Claims;
// using System.Text;
// using System.Threading.RateLimiting;
// using Microsoft.AspNetCore.Authentication.JwtBearer;
// using Microsoft.AspNetCore.RateLimiting;
// using Microsoft.EntityFrameworkCore;
// using Microsoft.IdentityModel.Tokens;
// using Motion.Api.Data;
// using Motion.Api.Hubs;
// using Motion.Api.Services;

// var builder = WebApplication.CreateBuilder(args);

// // Requests bigger than 16 KB are refused (nobody needs more to create a night)
// builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 16 * 1024);

// // Database
// builder.Services.AddDbContext<MotionDbContext>(options =>
//     options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

// // Guest tokens
// var jwtKey = builder.Configuration["Jwt:Key"]
//     ?? throw new InvalidOperationException("Jwt:Key is missing. Run: dotnet user-secrets set \"Jwt:Key\" \"<random value>\"");

// builder.Services.AddSingleton<GuestTokenService>();
// builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
//     .AddJwtBearer(options =>
//     {
//         options.TokenValidationParameters = new TokenValidationParameters
//         {
//             ValidateIssuer = true,
//             ValidIssuer = builder.Configuration["Jwt:Issuer"],
//             ValidateAudience = true,
//             ValidAudience = builder.Configuration["Jwt:Audience"],
//             ValidateIssuerSigningKey = true,
//             IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
//             ValidateLifetime = true
//         };

//         // Live connections send the token in the address, not in a header
//         options.Events = new JwtBearerEvents
//         {
//             OnMessageReceived = context =>
//             {
//                 var token = context.Request.Query["access_token"];
//                 if (!string.IsNullOrEmpty(token) &&
//                     context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
//                 {
//                     context.Token = token;
//                 }
//                 return Task.CompletedTask;
//             }
//         };
//     });
// builder.Services.AddAuthorization();

// // Limits against spam. Loose while developing, strict in production.
// // Each one can be overridden, for example: RateLimits__CreatePerHour=3 dotnet run
// var isDev = builder.Environment.IsDevelopment();
// var createPerHour = builder.Configuration.GetValue<int?>("RateLimits:CreatePerHour") ?? (isDev ? 200 : 10);
// var joinPerMinute = builder.Configuration.GetValue<int?>("RateLimits:JoinPerMinute") ?? (isDev ? 300 : 30);
// var perMinute     = builder.Configuration.GetValue<int?>("RateLimits:PerMinute")     ?? 120;

// static string Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

// builder.Services.AddRateLimiter(o =>
// {
//     o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
//     o.OnRejected = async (context, ct) =>
//     {
//         context.HttpContext.Response.ContentType = "application/json";
//         await context.HttpContext.Response.WriteAsync(
//             "{\"error\":\"Too many requests. Please wait a moment and try again.\"}", ct);
//     };

//     // Everyone: counted per person (their token), or per IP address if they have none
//     o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
//     {
//         var who = ctx.User.FindFirst("sub")?.Value
//                   ?? ctx.User.FindFirst(ClaimTypes.NameIdentifier)?.Value
//                   ?? Ip(ctx);
//         return RateLimitPartition.GetFixedWindowLimiter(who, _ => new FixedWindowRateLimiterOptions
//         {
//             PermitLimit = perMinute,
//             Window = TimeSpan.FromMinutes(1)
//         });
//     });

//     // Creating nights: per IP address, per hour
//     o.AddPolicy("create-night", ctx => RateLimitPartition.GetFixedWindowLimiter(
//         Ip(ctx), _ => new FixedWindowRateLimiterOptions
//         {
//             PermitLimit = createPerHour,
//             Window = TimeSpan.FromHours(1)
//         }));

//     // Joining: per IP address, per minute (makes guessing share codes pointless)
//     o.AddPolicy("join-night", ctx => RateLimitPartition.GetFixedWindowLimiter(
//         Ip(ctx), _ => new FixedWindowRateLimiterOptions
//         {
//             PermitLimit = joinPerMinute,
//             Window = TimeSpan.FromMinutes(1)
//         }));
// });

// // Live updates, and the job that ends and cleans up old nights
// builder.Services.AddSignalR();
// builder.Services.AddHostedService<NightCleanupService>();

// builder.Services.AddControllers();
// builder.Services.AddOpenApi();

// var app = builder.Build();

// if (app.Environment.IsDevelopment())
// {
//     app.MapOpenApi();
// }
// // 
// app.UseHttpsRedirection();
// app.UseAuthentication();   // must come before the rate limiter, so it can see who is calling
// app.UseRateLimiter();
// app.UseAuthorization();
// app.MapControllers();
// app.MapHub<NightHub>("/hubs/night");

// app.Run();
