using NumberSearch.DataAccess;

using System.Text;

using Xunit;

namespace NumberSearch.Tests
{
    // The build runs the tests with "Unit" in their name, these need no network and no credentials.
    public sealed class BillImageUnit : IDisposable
    {
        private readonly string _parent = Directory.CreateTempSubdirectory("billimages").FullName;
        private readonly string _root;
        private readonly BillImageStore _store;
        private readonly Guid _orderId = Guid.NewGuid();

        public BillImageUnit()
        {
            _root = Path.Combine(_parent, "bills");
            _store = new BillImageStore(_root);
        }

        public void Dispose() => Directory.Delete(_parent, true);

        private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

        private string Folder => Path.Combine(_root, _orderId.ToString());

        [Fact]
        public async Task RoundTripTest()
        {
            var name = await _store.SaveAsync(_orderId, "My Bill.PDF", Bytes("a bill"), TestContext.Current.CancellationToken);

            Assert.EndsWith(".PDF", name);
            Assert.True(Guid.TryParse(Path.GetFileNameWithoutExtension(name), out _));
            Assert.Equal([Path.Combine(Folder, name)], Directory.GetFiles(Folder));

            // The order id in the link may be written in upper case.
            foreach (var id in new[] { _orderId.ToString(), _orderId.ToString().ToUpperInvariant() })
            {
                using var reader = new StreamReader(_store.OpenRead(id, name)!);
                Assert.Equal("a bill", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
            }
        }

        [Fact]
        public async Task FilesArePrivateTest()
        {
            Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
            if (!OperatingSystem.IsWindows())
            {
                var name = await _store.SaveAsync(_orderId, "bill.pdf", Bytes("a bill"), TestContext.Current.CancellationToken);
                var folder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

                Assert.Equal(folder, File.GetUnixFileMode(_root));
                Assert.Equal(folder, File.GetUnixFileMode(Folder));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(Folder, name)));
            }
        }

        [Theory]
        [InlineData("bill.jpeg", ".jpeg")]
        [InlineData("bill", "")]
        [InlineData("bill.", "")]
        [InlineData(null, "")]
        [InlineData("bill.p/../../x", "")]
        [InlineData("../../etc/bill.pdf", ".pdf")]
        [InlineData("bill.p df", "")]
        [InlineData("bill.\0pdf", "")]
        [InlineData("bill.averylongextension", "")]
        public async Task ExtensionTest(string? original, string expected)
        {
            var name = await _store.SaveAsync(_orderId, original, Bytes("a bill"), TestContext.Current.CancellationToken);

            Assert.Equal(expected, Path.GetExtension(name));
            Assert.Equal([Path.Combine(Folder, name)], Directory.GetFiles(_parent, "*", SearchOption.AllDirectories));
        }

        [Fact]
        public void OlderNamesTest()
        {
            Directory.CreateDirectory(Folder);
            foreach (var name in new[] { "Example Statement.pdf", Guid.NewGuid().ToString(), $"{Guid.NewGuid()}_.pdf" })
            {
                File.WriteAllText(Path.Combine(Folder, name), "a bill");
                using var file = _store.OpenRead(_orderId.ToString(), name);
                Assert.NotNull(file);
            }
        }

        [Theory]
        [InlineData("../secret.txt")]
        [InlineData("../../secret.txt")]
        [InlineData("..\\secret.txt")]
        [InlineData("sub/inside.txt")]
        [InlineData("..")]
        [InlineData(".")]
        [InlineData(".hidden.tmp")]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData(null)]
        [InlineData("bill\0.pdf")]
        [InlineData("missing.pdf")]
        public void RefusedNamesTest(string? name)
        {
            Directory.CreateDirectory(Path.Combine(Folder, "sub"));
            File.WriteAllText(Path.Combine(_parent, "secret.txt"), "secret");
            File.WriteAllText(Path.Combine(_root, "secret.txt"), "secret");
            File.WriteAllText(Path.Combine(Folder, "sub", "inside.txt"), "secret");
            File.WriteAllText(Path.Combine(Folder, ".hidden.tmp"), "secret");

            Assert.Null(_store.OpenRead(_orderId.ToString(), name));
        }

        [Fact]
        public void RefusedFullPathTest()
        {
            var secret = Path.Combine(_parent, "secret.txt");
            File.WriteAllText(secret, "secret");

            Assert.Null(_store.OpenRead(_orderId.ToString(), secret));
        }

        [Theory]
        [InlineData("..")]
        [InlineData("not-a-guid")]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("7b0b2f6e-0000-4000-8000-000000000000")]
        public void RefusedOrdersTest(string? orderId)
        {
            Directory.CreateDirectory(_root);
            File.WriteAllText(Path.Combine(_parent, "bill.pdf"), "secret");

            Assert.Null(_store.OpenRead(orderId, "bill.pdf"));
        }

        [Fact]
        public async Task EmptyOrderTest()
        {
            await Assert.ThrowsAsync<BillImageException>(() => _store.SaveAsync(Guid.Empty, "bill.pdf", Bytes("a bill"), TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(_root));
        }

        [Fact]
        public async Task SizeLimitTest()
        {
            using var largest = new MemoryStream(new byte[BillImageStore.MaxBytes]);
            var name = await _store.SaveAsync(_orderId, "bill.pdf", largest, TestContext.Current.CancellationToken);
            Assert.Equal(BillImageStore.MaxBytes, new FileInfo(Path.Combine(Folder, name)).Length);

            using var tooLarge = new MemoryStream(new byte[BillImageStore.MaxBytes + 1]);
            await Assert.ThrowsAsync<BillImageException>(() => _store.SaveAsync(_orderId, "bill.pdf", tooLarge, TestContext.Current.CancellationToken));
            // Nothing half written stays behind.
            Assert.Single(Directory.GetFiles(Folder));
        }

        [Fact]
        public void RootTest()
        {
            Assert.Throws<ArgumentException>(() => new BillImageStore("bills"));
            _ = new BillImageStore(null);
            _ = new BillImageStore("");
        }
    }
}
