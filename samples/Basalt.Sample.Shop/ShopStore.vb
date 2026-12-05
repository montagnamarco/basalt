Imports Microsoft.Data.Sqlite
Imports Microsoft.AspNetCore.Hosting
Imports Microsoft.AspNetCore.Identity
Imports System.IO
Imports Microsoft.Extensions.Configuration

Public Class ShopStore
    Private ReadOnly connectionString As String
    Private ReadOnly passwordHasher As New PasswordHasher(Of String)

    Public Sub New(environment As IWebHostEnvironment, configuration As IConfiguration)
        Dim folder = Path.Combine(environment.ContentRootPath, "App_Data")
        Directory.CreateDirectory(folder)
        Dim databasePath = configuration("Shop:DatabasePath")
        If String.IsNullOrWhiteSpace(databasePath) Then databasePath = Path.Combine(folder, "shop.db")
        connectionString = New SqliteConnectionStringBuilder With {
            .DataSource = databasePath, .ForeignKeys = True}.ToString()
    End Sub

    Private Function OpenConnection() As SqliteConnection
        Dim connection As New SqliteConnection(connectionString)
        connection.Open()
        Return connection
    End Function

    Public Sub Initialize()
        Using connection = OpenConnection(), command = connection.CreateCommand()
            command.CommandText = "
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS Products(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Description TEXT NOT NULL, PriceCents INTEGER NOT NULL, Photo TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS Users(Id INTEGER PRIMARY KEY, Email TEXT NOT NULL UNIQUE, PasswordHash TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS Orders(Id INTEGER PRIMARY KEY, UserId INTEGER NOT NULL REFERENCES Users(Id), FullName TEXT NOT NULL, Address TEXT NOT NULL, CreatedUtc TEXT NOT NULL, Payment TEXT NOT NULL CHECK(Payment='Cash'), TotalCents INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS OrderLines(OrderId INTEGER NOT NULL REFERENCES Orders(Id), ProductId INTEGER NOT NULL REFERENCES Products(Id), ProductName TEXT NOT NULL, Size TEXT NOT NULL, Color TEXT NOT NULL, Quantity INTEGER NOT NULL CHECK(Quantity BETWEEN 1 AND 10), UnitPriceCents INTEGER NOT NULL);
                INSERT OR IGNORE INTO Products VALUES
                (1, 'Essential Tee', 'Cotone morbido, vestibilità regular. Il classico di ogni giorno.', 1990, '/images/essential.jpg'),
                (2, 'Weekend Tee', 'Taglio rilassato e cotone pesante per i tuoi giorni liberi.', 2490, '/images/weekend.jpg'),
                (3, 'Studio Tee', 'Linee pulite, girocollo e dettagli essenziali.', 2990, '/images/studio.jpg');"
            command.ExecuteNonQuery()
        End Using
    End Sub

    Public Function Products() As List(Of Product)
        Dim catalog As New List(Of Product)
        Using connection = OpenConnection(), command = connection.CreateCommand()
            command.CommandText = "SELECT Id, Name, Description, PriceCents, Photo FROM Products ORDER BY Id"
            Using reader = command.ExecuteReader()
                While reader.Read()
                    catalog.Add(New Product With {.Id = reader.GetInt32(0), .Name = reader.GetString(1),
                        .Description = reader.GetString(2), .PriceCents = reader.GetInt32(3), .Photo = reader.GetString(4)})
                End While
            End Using
        End Using
        Return catalog
    End Function

    Public Function Register(email As String, password As String) As Long?
        email = email.Trim().ToUpperInvariant()
        Using connection = OpenConnection(), command = connection.CreateCommand()
            command.CommandText = "INSERT INTO Users(Email, PasswordHash) VALUES($email, $hash) RETURNING Id"
            command.Parameters.AddWithValue("$email", email)
            command.Parameters.AddWithValue("$hash", passwordHasher.HashPassword(email, password))
            Try
                Return CLng(command.ExecuteScalar())
            Catch exception As SqliteException When exception.SqliteErrorCode = 19
                Return Nothing
            End Try
        End Using
    End Function

    Public Function Authenticate(email As String, password As String) As Long?
        email = email.Trim().ToUpperInvariant()
        Using connection = OpenConnection(), command = connection.CreateCommand()
            command.CommandText = "SELECT Id, PasswordHash FROM Users WHERE Email=$email"
            command.Parameters.AddWithValue("$email", email)
            Using reader = command.ExecuteReader()
                If reader.Read() AndAlso passwordHasher.VerifyHashedPassword(email, reader.GetString(1), password) <> PasswordVerificationResult.Failed Then
                    Return reader.GetInt64(0)
                End If
            End Using
        End Using
        Return Nothing
    End Function

    Public Function PlaceOrder(userId As Long, delivery As Delivery, lines As List(Of CartLine)) As Long
        Using connection = OpenConnection(), transaction = connection.BeginTransaction()
            ' Read prices again inside the transaction; never accept amounts from the browser.
            Dim totalCents = 0
            For Each line In lines
                Using priceCommand = connection.CreateCommand()
                    priceCommand.Transaction = transaction
                    priceCommand.CommandText = "SELECT Name, PriceCents FROM Products WHERE Id=$id"
                    priceCommand.Parameters.AddWithValue("$id", line.ProductId)
                    Using reader = priceCommand.ExecuteReader()
                        If Not reader.Read() Then Throw New InvalidOperationException("Product unavailable.")
                        line.Product = New Product With {.Name = reader.GetString(0), .PriceCents = reader.GetInt32(1)}
                        totalCents += line.Product.PriceCents * line.Quantity
                    End Using
                End Using
            Next

            Dim orderId As Long
            Using command = connection.CreateCommand()
                command.Transaction = transaction
                command.CommandText = "INSERT INTO Orders(UserId, FullName, Address, CreatedUtc, Payment, TotalCents) VALUES($user, $name, $address, $created, 'Cash', $total) RETURNING Id"
                command.Parameters.AddWithValue("$user", userId)
                command.Parameters.AddWithValue("$name", delivery.FullName.Trim())
                command.Parameters.AddWithValue("$address", delivery.Address.Trim())
                command.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"))
                command.Parameters.AddWithValue("$total", totalCents)
                orderId = CLng(command.ExecuteScalar())
            End Using

            For Each line In lines
                Using command = connection.CreateCommand()
                    command.Transaction = transaction
                    command.CommandText = "INSERT INTO OrderLines VALUES($order, $product, $name, $size, $color, $quantity, $price)"
                    command.Parameters.AddWithValue("$order", orderId)
                    command.Parameters.AddWithValue("$product", line.ProductId)
                    command.Parameters.AddWithValue("$name", line.Product.Name)
                    command.Parameters.AddWithValue("$size", line.Size)
                    command.Parameters.AddWithValue("$color", line.Color)
                    command.Parameters.AddWithValue("$quantity", line.Quantity)
                    command.Parameters.AddWithValue("$price", line.Product.PriceCents)
                    command.ExecuteNonQuery()
                End Using
            Next
            transaction.Commit()
            Return orderId
        End Using
    End Function
End Class
