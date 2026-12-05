@ModelType Credentials
<section class="account"><p class="eyebrow">IL TUO ACCOUNT</p><h1>Bentornato.</h1>
<form action="/Shop/Login" method="post">
    @Html.AntiForgeryToken()
    <div asp-validation-summary="All" class="validation"></div>
    <label>Email<input asp-for="Email" type="email" autocomplete="email" required="required" maxlength="254" /></label>
    <label>Password<input name="Password" type="password" minlength="10" maxlength="128" autocomplete="current-password" required="required" /></label>
    <p>La password deve contenere almeno 10 caratteri.</p>
    <button type="submit">Accedi →</button>
</form><p><a href="/Shop/Register">Non hai un account? Registrati</a></p></section>
