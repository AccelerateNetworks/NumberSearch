"""The check must catch a filled setting. A check that cannot fail protects nothing."""
import json
import pathlib
import tempfile

import check_secrets as c

assert list(c.filled({"ConnectionStrings": {"Anything": "x"}})) == ["ConnectionStrings:Anything"]
assert list(c.filled({"Other": {"ApiToken": "x"}, "List": [{"Password": 5}]})) == ["Other:ApiToken", "List:0:Password"]
assert list(c.filled({"ConnectionStrings": {"A": "", "B": None}, "Logging": {"LogLevel": {"Default": "Warning"}}})) == []
assert list(c.filled({"ConnectionStrings": {"FirstPointOutboundMessageURL": "https://user:pass@example.com/x"}})) != []

# What the old pipeline did: it filled the settings file of the repository and shipped it.
shipped = json.loads((c.ROOT / "NumberSearch.Mvc/appsettings.json").read_text(encoding="utf-8-sig"))
assert list(c.filled(shipped)) == []
names = list(shipped["ConnectionStrings"])
assert len(names) > 20
shipped["ConnectionStrings"] = dict.fromkeys(names, "x")
assert list(c.filled(shipped)) == ["ConnectionStrings:" + name for name in names]

original = b'{"ConnectionStrings":{"PostgresqlProd":""}}'
with tempfile.TemporaryDirectory() as t:
    folder = pathlib.Path(t)
    settings = folder / "appsettings.Production.json"
    settings.write_bytes(original)
    assert c.check(folder, [settings.name], {original}) == []
    settings.write_text(json.dumps({"ConnectionStrings": {"PostgresqlProd": "Host=db;Password=x"}}))
    assert len(c.check(folder, [settings.name], {original})) == 2
    assert len(c.check(folder, ["a/server.pem", "x.pfx", "secrets.json", ".env"])) == 4
print("secret check tests passed")
