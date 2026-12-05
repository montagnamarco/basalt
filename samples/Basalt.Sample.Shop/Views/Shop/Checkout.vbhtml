@ModelType Delivery
<section class="account"><p class="eyebrow">ULTIMO PASSAGGIO</p><h1>Dove spediamo?</h1>
<form action="/Shop/Checkout" method="post">
    @Html.AntiForgeryToken()
    <div asp-validation-summary="All" class="validation"></div>
    <label>Nome e cognome<input asp-for="FullName" autocomplete="name" maxlength="120" required="required" /></label>
    <label>Indirizzo completo, CAP e città<textarea asp-for="Address" autocomplete="street-address" maxlength="300" required="required"></textarea></label>
    <div class="notice"><strong>Contanti alla consegna</strong><p>Spedizione gratuita. Totale da pagare: @ViewData("Total")</p><p>Questo sito è una demo: non verrà effettuata alcuna spedizione.</p></div>
    <button type="submit">Conferma ordine →</button>
</form></section>
