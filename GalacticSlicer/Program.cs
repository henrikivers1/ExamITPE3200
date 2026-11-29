using GalacticSlicer.Models;
using Microsoft.EntityFrameworkCore;
using Serilog;
using GalacticSlicer.DAL;
using Microsoft.AspNetCore.Identity;
using GalacticSlicer.Services;
using GalacticSlicer.Helpers;

var builder = WebApplication.CreateBuilder(args);

// Creates one log file per day (the name only uses the date).
// Example: logs/log-2026-09-30.txt
var logFileName = $"logs/log-{DateTime.Now:yyyy-MM-dd}.txt";

// Configures Serilog.
// WriteTo.File means that log messages will be saved in the file above.
// CreateLogger creates the logger with this configuration.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.File(logFileName)
    .CreateLogger();

// Tells ASP.NET Core to use Serilog as the logging system.
builder.Host.UseSerilog();

builder.Services.AddDbContext<GalacticSlicerDbContext>(options =>
{
    options.UseSqlite(
        builder.Configuration["ConnectionStrings:GalacticSlicerDbContextConnection"] ?? throw new InvalidOperationException("Connection string 'GalacticSlicerDbContextConnection' not found."));
});

builder.Services.AddDefaultIdentity<IdentityUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = false; // no email confirmation needed

    // Lock an account for 5 minutes after 5 wrong passwords in a row, so passwords can't be guessed endlessly
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
})
.AddRoles<IdentityRole>()   // enables roles, so we can use [Authorize(Roles = "Admin")]
.AddEntityFrameworkStores<GalacticSlicerDbContext>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";       // where [Authorize] sends users who aren't logged in
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Home/HttpStatus/403";   // logged in but not Admin -> friendly 403 page
});

builder.Services.AddScoped<IChallengeRepository, ChallengeRepository>();
builder.Services.AddScoped<ICharacterRepository, CharacterRepository>();
builder.Services.AddScoped<IPlanetRepository, PlanetRepository>();

// Add services to the container.
// LogExceptionFilter logs any unhandled error in a controller and shows the friendly error page
builder.Services.AddControllersWithViews(options => options.Filters.Add<LogExceptionFilter>());
builder.Services.AddScoped<IRankService, RankService>();
builder.Services.AddScoped<IPlayerProgressService, PlayerProgressService>();
builder.Services.AddScoped<IChallengeCompletionService, ChallengeCompletionService>();
builder.Services.AddScoped<ICharacterService, CharacterService>();
builder.Services.AddScoped<IPlanetProgressService, PlanetProgressService>();
builder.Services.AddScoped<IQuestionService, QuestionService>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    await DBInit.SeedAsync(app);
    await DBInit.SeedAdminAsync(app);   // Admin role + admin user (admin / Admin123!) + standard user (user / User123!)
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
    app.UseHttpsRedirection();
}

// 404, 400 ... without a body are re-run through HomeController.HttpStatus, which shows a friendly page
app.UseStatusCodePagesWithReExecute("/Home/HttpStatus/{0}");
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();
