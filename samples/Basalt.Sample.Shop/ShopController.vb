Imports System.Security.Claims
Imports System.Text.Json
Imports Microsoft.AspNetCore.Authentication
Imports Microsoft.AspNetCore.Authentication.Cookies
Imports Microsoft.AspNetCore.Authorization
Imports Microsoft.AspNetCore.Http
Imports Microsoft.AspNetCore.Mvc

<AutoValidateAntiforgeryToken>
Public Class ShopController
    Inherits Controller

    Private ReadOnly store As ShopStore
    Private Shared ReadOnly sizes As String() = {"XS", "S", "M", "L", "XL", "XXL"}
    Private Shared ReadOnly colors As String() = {"Bianco", "Nero", "Blu"}

    Public Sub New(store As ShopStore)
        Me.store = store
    End Sub

    Public Function Index() As IActionResult
        Return View(New ShopPage With {.Products = store.Products()})
    End Function

    Private Function ReadCart() As List(Of CartLine)
        Dim serialized = HttpContext.Session.GetString("cart")
        If String.IsNullOrEmpty(serialized) Then Return New List(Of CartLine)
        Return JsonSerializer.Deserialize(Of List(Of CartLine))(serialized)
    End Function

    Private Sub SaveCart(lines As List(Of CartLine))
        HttpContext.Session.SetString("cart", JsonSerializer.Serialize(lines))
    End Sub

    Private Function CartPage() As ShopPage
        Dim catalog = store.Products()
        Dim lines = ReadCart()
        For Each line In lines
            line.Product = catalog.Single(Function(product) product.Id = line.ProductId)
        Next
        Dim totalCents = lines.Sum(Function(line) line.Product.PriceCents * line.Quantity)
        Return New ShopPage With {.Lines = lines,
            .Total = (totalCents / 100D).ToString("C", Globalization.CultureInfo.GetCultureInfo("it-IT"))}
    End Function

    Public Function Cart() As IActionResult
        Return View(CartPage())
    End Function

    <HttpPost>
    Public Function Add(productId As Integer, size As String, color As String, quantity As Integer) As IActionResult
        If Not sizes.Contains(size) OrElse Not colors.Contains(color) OrElse quantity < 1 OrElse quantity > 10 Then Return BadRequest()
        If Not store.Products().Any(Function(product) product.Id = productId) Then Return NotFound()

        Dim lines = ReadCart()
        Dim existing = lines.FirstOrDefault(Function(line) line.ProductId = productId AndAlso line.Size = size AndAlso line.Color = color)
        If existing Is Nothing Then
            If lines.Count >= 30 Then Return BadRequest()
            lines.Add(New CartLine With {.ProductId = productId, .Size = size, .Color = color, .Quantity = quantity})
        Else
            If existing.Quantity + quantity > 10 Then
                TempData("Message") = "Massimo 10 magliette per variante."
                Return RedirectToAction(NameOf(Cart))
            End If
            existing.Quantity += quantity
        End If
        SaveCart(lines)
        Return RedirectToAction(NameOf(Cart))
    End Function

    <HttpPost>
    Public Function Remove(productId As Integer, size As String, color As String) As IActionResult
        Dim lines = ReadCart()
        lines.RemoveAll(Function(line) line.ProductId = productId AndAlso line.Size = size AndAlso line.Color = color)
        SaveCart(lines)
        Return RedirectToAction(NameOf(Cart))
    End Function

    Public Function Login() As IActionResult
        Return View(New Credentials)
    End Function

    Public Function Register() As IActionResult
        Return View(New Credentials)
    End Function

    <HttpPost>
    Public Async Function Login(credentials As Credentials) As Task(Of IActionResult)
        If Not ModelState.IsValid Then Return View(credentials)
        Dim userId = store.Authenticate(credentials.Email, credentials.Password)
        If Not userId.HasValue Then
            ModelState.AddModelError("", "Email o password non validi.")
            Return View(credentials)
        End If
        Await SignIn(userId.Value, credentials.Email)
        Return RedirectToAction(NameOf(Cart))
    End Function

    <HttpPost>
    Public Async Function Register(credentials As Credentials) As Task(Of IActionResult)
        If Not ModelState.IsValid Then Return View(credentials)
        Dim userId = store.Register(credentials.Email, credentials.Password)
        If Not userId.HasValue Then
            ModelState.AddModelError("", "Impossibile registrare questo indirizzo email.")
            Return View(credentials)
        End If
        Await SignIn(userId.Value, credentials.Email)
        Return RedirectToAction(NameOf(Cart))
    End Function

    Private Async Function SignIn(userId As Long, email As String) As Task
        Dim claims = {New Claim(ClaimTypes.NameIdentifier, userId.ToString()), New Claim(ClaimTypes.Name, email.Trim())}
        Dim identity As New ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)
        Await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, New ClaimsPrincipal(identity))
    End Function

    <HttpPost>
    Public Async Function Logout() As Task(Of IActionResult)
        Await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)
        HttpContext.Session.Clear()
        Return RedirectToAction(NameOf(Index))
    End Function

    <Authorize>
    Public Function Checkout() As IActionResult
        If ReadCart().Count = 0 Then Return RedirectToAction(NameOf(Cart))
        ViewData("Total") = CartPage().Total
        Return View(New Delivery)
    End Function

    <Authorize, HttpPost>
    Public Function Checkout(delivery As Delivery) As IActionResult
        Dim lines = ReadCart()
        If lines.Count = 0 Then Return RedirectToAction(NameOf(Cart))
        If Not ModelState.IsValid Then
            ViewData("Total") = CartPage().Total
            Return View(delivery)
        End If

        Dim userId = Long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier))
        Dim orderId = store.PlaceOrder(userId, delivery, lines)
        HttpContext.Session.Remove("cart")
        TempData("OrderId") = orderId.ToString()
        Return RedirectToAction(NameOf(Confirmation))
    End Function

    <Authorize>
    Public Function Confirmation() As IActionResult
        Dim orderId = TryCast(TempData("OrderId"), String)
        If orderId Is Nothing Then Return RedirectToAction(NameOf(Index))
        Return View(New ShopPage With {.OrderId = Long.Parse(orderId)})
    End Function
End Class
