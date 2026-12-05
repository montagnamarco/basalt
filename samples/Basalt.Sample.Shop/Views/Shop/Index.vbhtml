@ModelType ShopPage
<section class="hero">
    <div><p class="eyebrow">THE EVERYDAY COLLECTION / 2026</p><h1>Meno rumore.<br />Più carattere.</h1><p>Tre magliette, mille modi di essere te.<br />Scegli il tuo colore. Trova la tua taglia.</p><a class="button" href="#collection">Scopri la collezione ↗</a></div>
    <img src="/images/weekend.jpg" alt="Maglietta della collezione THREAD" />
</section>
<section id="collection">
    <div class="section-title"><h2>Le tue nuove preferite</h2><span>01 — 03 / Cotone, senza compromessi</span></div>
    <div class="products">
        @For Each product In Model.Products
            <article class="product">
                <img src="@product.Photo" alt="@product.Name" />
                <div class="section-title"><h3>@product.Name</h3><strong>@product.Price</strong></div>
                <p>@product.Description</p>
                <form action="/Shop/Add" method="post">
                    @Html.AntiForgeryToken()
                    <input type="hidden" name="productId" value="@product.Id" />
                    <label>Taglia<select name="size"><option>XS</option><option>S</option><option selected="selected">M</option><option>L</option><option>XL</option><option>XXL</option></select></label>
                    <label>Colore<select name="color"><option>Bianco</option><option>Nero</option><option>Blu</option></select></label>
                    <label>Quantità<input type="number" name="quantity" min="1" max="10" value="1" required="required" /></label>
                    <button type="submit">Aggiungi al carrello +</button>
                </form>
            </article>
        Next
    </div>
</section>
<section class="benefits"><p><strong>100% cotone</strong><br />Comfort tutti i giorni</p><p><strong>XS — XXL</strong><br />Tre colori per ogni modello</p><p><strong>Solo contanti</strong><br />Paghi quando ricevi</p></section>
