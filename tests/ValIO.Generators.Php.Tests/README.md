# ValIO.Generators.Php.Tests

Test suite for the [`ValIO.Generators.Php`](../../src/ValIO.Generators.Php) plugin.
NUnit 4 + FluentAssertions.

```bash
dotnet test tests/ValIO.Generators.Php.Tests
```

The native Guzzle cases run generated PHP sources against a real Guzzle client with its in-process `MockHandler`. Set `VALIO_PHP_GUZZLE_AUTOLOAD` to a Composer `vendor/autoload.php` containing Guzzle 7. Set `VALIO_PHP_EXECUTABLE` if PHP 8.2 or newer is available outside `PATH`.

See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md) §9.
