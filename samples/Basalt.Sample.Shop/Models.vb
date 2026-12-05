Imports System.ComponentModel.DataAnnotations

Public Class Product
    Public Property Id As Integer
    Public Property Name As String = ""
    Public Property Description As String = ""
    Public Property PriceCents As Integer
    Public Property Photo As String = ""
    Public ReadOnly Property Price As String
        Get
            Return (PriceCents / 100D).ToString("C", Globalization.CultureInfo.GetCultureInfo("it-IT"))
        End Get
    End Property
End Class

Public Class CartLine
    Public Property ProductId As Integer
    Public Property Size As String = ""
    Public Property Color As String = ""
    Public Property Quantity As Integer
    Public Property Product As Product
    Public ReadOnly Property Total As String
        Get
            Return (Product.PriceCents * Quantity / 100D).ToString("C", Globalization.CultureInfo.GetCultureInfo("it-IT"))
        End Get
    End Property
End Class

Public Class ShopPage
    Public Property Products As New List(Of Product)
    Public Property Lines As New List(Of CartLine)
    Public Property OrderId As Long
    Public Property Total As String = ""
End Class

Public Class Credentials
    <Required, EmailAddress, StringLength(254)>
    Public Property Email As String = ""
    <Required, StringLength(128, MinimumLength:=10)>
    Public Property Password As String = ""
End Class

Public Class Delivery
    <Required, StringLength(120)>
    Public Property FullName As String = ""
    <Required, StringLength(300)>
    Public Property Address As String = ""
End Class
