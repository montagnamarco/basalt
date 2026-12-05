"""Exercise the real MVC application with an isolated SQLite database."""
import contextlib
import html
import http.cookiejar
import os
from pathlib import Path
import re
import socket
import sqlite3
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request


class Browser:
    def __init__(self, base_url):
        self.base_url = base_url
        self.client = urllib.request.build_opener(
            urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def request(self, path, fields=None):
        encoded = None if fields is None else urllib.parse.urlencode(fields).encode()
        try:
            with self.client.open(self.base_url + path, encoded, timeout=10) as response:
                return response.status, response.read().decode()
        except urllib.error.HTTPError as error:
            return error.code, error.read().decode()

    def post(self, path, fields, token_page=None):
        status, body = self.request(token_page or path)
        assert status == 200, (status, body)
        token = re.search(r'name="__RequestVerificationToken"[^>]*value="([^"]+)"', body)
        assert token, body
        fields = dict(fields, __RequestVerificationToken=html.unescape(token[1]))
        return self.request(path, fields)


def verify(base_url, database):
    browser = Browser(base_url)
    status, body = browser.request('/')
    assert status == 200 and 'Essential Tee' in body and 'Studio Tee' in body
    for photo in ('essential', 'weekend', 'studio'):
        with browser.client.open(base_url + '/images/' + photo + '.jpg') as response:
            assert response.status == 200 and response.headers['Content-Type'] == 'image/jpeg'
    assert browser.request('/Shop/Add', {'productId': 1})[0] == 400
    assert 'Accedi' in browser.request('/Shop/Checkout')[1]
    variant = dict(productId=1, size='M', color='Blu', quantity=2)
    assert browser.post('/Shop/Add', dict(variant, size='INVALID'), '/')[0] == 400
    assert browser.post('/Shop/Add', dict(variant, quantity=11), '/')[0] == 400
    assert browser.post('/Shop/Add', dict(variant, productId=999), '/')[0] == 404
    assert 'Essential Tee' in browser.post('/Shop/Add', variant, '/')[1]
    assert 'vuoto' in browser.post('/Shop/Remove', variant, '/Shop/Cart')[1]
    browser.post('/Shop/Add', variant, '/')
    credentials = dict(Email='shopper@example.test', Password='Demo-password-123!')
    assert browser.post('/Shop/Register', credentials)[0] == 200
    assert 'shopper@example.test' in browser.request('/Shop/Cart')[1]
    assert browser.post('/Shop/Logout', {}, '/')[0] == 200
    assert 'vuoto' in browser.request('/Shop/Cart')[1]
    assert 'non validi' in browser.post('/Shop/Login', dict(credentials, Password='Wrong-password!'))[1]
    assert browser.post('/Shop/Login', credentials)[0] == 200
    browser.post('/Shop/Add', variant, '/')
    assert 'Ordine ricevuto' not in browser.post('/Shop/Checkout', dict(FullName='', Address=''))[1]
    status, body = browser.post('/Shop/Checkout', dict(FullName='Demo Customer', Address='Demo Street 1, 00100 Roma'))
    assert status == 200 and 'Ordine ricevuto' in body, body
    assert 'vuoto' in browser.request('/Shop/Cart')[1]
    assert browser.post('/Shop/Checkout', dict(FullName='Demo Customer', Address='Demo Street'), '/Shop/Login')[0] == 200
    with sqlite3.connect(database) as connection:
        assert connection.execute('SELECT Payment, TotalCents FROM Orders').fetchall() == [('Cash', 3980)]
        assert connection.execute('SELECT Size, Color, Quantity, UnitPriceCents FROM OrderLines').fetchall() == [('M', 'Blu', 2, 1990)]
        password_hash = connection.execute('SELECT PasswordHash FROM Users').fetchone()[0]
        assert password_hash != credentials['Password'] and len(password_hash) > 50
    print('PASS: catalog, local photos, antiforgery, variant validation, cart, registration, login and atomic cash checkout.')


def main():
    project = Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory(prefix='basalt-shop-') as temporary:
        database = Path(temporary) / 'test.db'
        with contextlib.closing(socket.socket()) as listener:
            listener.bind(('127.0.0.1', 0))
            port = listener.getsockname()[1]
        base_url = f'http://127.0.0.1:{port}'
        environment = dict(os.environ, Shop__DatabasePath=str(database), ASPNETCORE_ENVIRONMENT='Development')
        with (Path(temporary) / 'server.log').open('w+') as log:
            server = subprocess.Popen(['dotnet', 'run', '--no-build', '--project', str(project), '--urls', base_url],
                                      env=environment, stdout=log, stderr=subprocess.STDOUT)
            try:
                for attempt in range(100):
                    try:
                        if Browser(base_url).request('/')[0] == 200:
                            break
                    except (OSError, urllib.error.URLError):
                        pass
                    if server.poll() is not None:
                        raise RuntimeError('The shop exited during startup.')
                    time.sleep(0.1)
                else:
                    raise RuntimeError('The shop did not become ready.')
                verify(base_url, database)
            except Exception:
                log.flush()
                log.seek(0)
                print(log.read())
                raise
            finally:
                server.terminate()
                try:
                    server.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    server.kill()
                    server.wait()


if __name__ == '__main__':
    main()
