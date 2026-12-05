<!DOCTYPE html>
<html lang="it">
<head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width, initial-scale=1" />
    <title>THREAD — Magliette, ogni giorno</title>
    <link rel="stylesheet" href="/css/shop.css" />
</head>
<body>
    <div class="announcement">SPEDIZIONE GRATUITA · PAGAMENTO IN CONTANTI ALLA CONSEGNA</div>
    <header>
        <a class="brand" href="/">THREAD<span> / everyday essentials</span></a>
        <nav aria-label="Navigazione principale">
            <a href="/">Collezione</a>
            <a href="/Shop/Cart">Carrello</a>
            @If User.Identity.IsAuthenticated Then
                <span>@User.Identity.Name</span>
                <form action="/Shop/Logout" method="post">
                    @Html.AntiForgeryToken()
                    <button class="link" type="submit">Esci</button>
                </form>
            Else
                <a href="/Shop/Login">Accedi</a>
                <a href="/Shop/Register">Registrati</a>
            End If
        </nav>
    </header>
    <main>
        @If TempData("Message") IsNot Nothing Then
            <p class="notice">@TempData("Message")</p>
        End If
        @RenderBody()
    </main>
    <footer><strong>THREAD</strong><p>Un piccolo guardaroba. Infinite possibilità.</p><p>Negozio dimostrativo Basalt · Nessun pagamento reale · Foto illustrative</p></footer>
</body>
</html>
