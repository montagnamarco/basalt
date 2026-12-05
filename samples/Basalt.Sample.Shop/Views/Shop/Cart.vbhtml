@ModelType ShopPage
<p class="eyebrow">IL TUO GUARDAROBA, QUASI PRONTO</p><h1>Carrello</h1>
@If Model.Lines.Count = 0 Then
    <p>Il carrello è vuoto. Trova la tua prossima maglietta.</p><a class="button" href="/">Esplora la collezione</a>
Else
    @For Each line In Model.Lines
        <article class="cart-line">
            <img src="@line.Product.Photo" alt="@line.Product.Name" />
            <div><h2>@line.Product.Name</h2><p>@line.Size / @line.Color · Quantità: @line.Quantity</p><strong>@line.Total</strong></div>
            <form action="/Shop/Remove" method="post">
                @Html.AntiForgeryToken()
                <input type="hidden" name="productId" value="@line.ProductId" />
                <input type="hidden" name="size" value="@line.Size" />
                <input type="hidden" name="color" value="@line.Color" />
                <button type="submit">Rimuovi</button>
            </form>
        </article>
    Next
    <div class="summary"><p>Spedizione gratuita · Contanti alla consegna</p><h2>Totale @Model.Total</h2><a class="button" href="/Shop/Checkout">Procedi al checkout →</a></div>
End If
