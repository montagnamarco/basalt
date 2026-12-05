Imports Basalt.Razor.Vb.AspNetCore
Imports Microsoft.AspNetCore.Authentication.Cookies
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.Extensions.DependencyInjection

Public Module Program
    Public Sub Main(args As String())
        Dim builder = WebApplication.CreateBuilder(args)
        builder.Services.AddControllersWithViews()
        builder.Services.AddVbViews()
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(
            Sub(options)
                options.LoginPath = "/Shop/Login"
                options.Cookie.Name = "BasaltShop.Auth"
                options.ExpireTimeSpan = TimeSpan.FromHours(8)
            End Sub)
        builder.Services.AddAuthorization()
        builder.Services.AddDistributedMemoryCache()
        builder.Services.AddSession(Sub(options)
                                        options.Cookie.IsEssential = True
                                        options.Cookie.HttpOnly = True
                                    End Sub)
        builder.Services.AddSingleton(Of ShopStore)()

        Dim app = builder.Build()
        app.Services.GetRequiredService(Of ShopStore)().Initialize()
        app.UseStaticFiles()
        app.UseRouting()
        app.UseSession()
        app.UseAuthentication()
        app.UseAuthorization()
        app.MapControllerRoute("default", "{controller=Shop}/{action=Index}/{id?}")
        app.Run()
    End Sub
End Module
