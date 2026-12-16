using Microsoft.AspNetCore.DataProtection;
var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();
builder.Services.AddSingleton<IcsCompare.Web.Services.ComparisonJobs>();
builder.Services.AddSingleton<IcsCompare.Web.Services.CredentialStore>();
builder.Services.AddSingleton<IcsCompare.Web.Services.ConnectionProfiles>();
// Data Protection protects its key ring with DPAPI on Windows and with file permissions elsewhere.
builder.Services.AddDataProtection().SetApplicationName("IcsCompare");

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

if (app.Configuration.GetValue<bool>("UseHttps")) app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Compare}/{action=Index}/{id?}");

app.Run();
