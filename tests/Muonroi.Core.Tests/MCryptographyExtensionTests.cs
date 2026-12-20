using System.Reflection;
using System.Security.Cryptography;

namespace Muonroi.Core.Tests;

public class MCryptographyExtensionTests
{
    private const string TestKey = "my-super-secret-key-123";

    [Fact]
    public void Encrypt_Null_Or_Empty_Returns_Input()
    {
        MCryptographyExtension.Encrypt(TestKey, string.Empty).Should().BeEmpty();
        MCryptographyExtension.Encrypt(TestKey, null!).Should().BeNull();
    }

    [Fact]
    public void Decrypt_Null_Or_Empty_Returns_Input()
    {
        MCryptographyExtension.Decrypt(TestKey, string.Empty).Should().BeEmpty();
        MCryptographyExtension.Decrypt(TestKey, null!).Should().BeNull();
        MCryptographyExtension.Decrypt(TestKey, string.Empty, "salt").Should().BeEmpty();
        MCryptographyExtension.Decrypt(TestKey, null!, "salt").Should().BeNull();
    }

    [Fact]
    public void Encrypt_And_Decrypt_RoundTrip_Succeeds()
    {
        const string plainText = "Hello Muonroi Core Cryptography! 12345";

        string cipherText = MCryptographyExtension.Encrypt(TestKey, plainText);
        string decrypted = MCryptographyExtension.Decrypt(TestKey, cipherText);

        cipherText.Should().NotBe(plainText);
        decrypted.Should().Be(plainText);
    }

    [Fact]
    public void Decrypt_With_FingerprintSalt_Uses_Derived_Key()
    {
        const string salt = "project-seed-salt";
        const string plainText = "salted-secret-value";
        string derivedKey = MCryptographyExtension.GenerateSha256String(TestKey + salt);
        string cipherText = MCryptographyExtension.Encrypt(derivedKey, plainText);

        string decrypted = MCryptographyExtension.Decrypt(TestKey, cipherText, salt);

        decrypted.Should().Be(plainText);
    }

    [Fact]
    public void Decrypt_With_Wrong_Key_Throws_CryptographicException()
    {
        string cipherText = MCryptographyExtension.Encrypt(TestKey, "sensitive-data");

        Action act = () => MCryptographyExtension.Decrypt("wrong-key", cipherText);

        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void GenerateSha256String_Returns_Lowercase_Hex_Hash()
    {
        string hash = MCryptographyExtension.GenerateSha256String("abc");

        hash.Should().Be("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    }

    [Fact]
    public void GetMethodIntegrityHash_Managed_Method_Returns_Uppercase_Sha256_Hex()
    {
        MethodInfo method = typeof(MCryptographyExtension).GetMethod(nameof(MCryptographyExtension.GenerateSha256String))!;

        string hash = MCryptographyExtension.GetMethodIntegrityHash(method);

        hash.Should().HaveLength(64);
        hash.Should().MatchRegex("^[0-9A-F]{64}$");
    }

    [Fact]
    public void GetMethodIntegrityHash_Interface_Method_Returns_NativeOrJitProtected()
    {
        MethodInfo method = typeof(IComparable).GetMethod(nameof(IComparable.CompareTo))!;

        string hash = MCryptographyExtension.GetMethodIntegrityHash(method);

        hash.Should().Be("NATIVE_OR_JIT_PROTECTED");
    }

    [Fact]
    public void GetMethodIntegrityHash_Null_IlBytes_Returns_EmptyBody()
    {
        MethodBase fakeMethod = new FakeMethodBase(new NullIlMethodBody());

        string hash = MCryptographyExtension.GetMethodIntegrityHash(fakeMethod);

        hash.Should().Be("EMPTY_BODY");
    }

    [Fact]
    public void GetMethodIntegrityHash_When_Exception_Thrown_Returns_IntegrityCheckFailed()
    {
        string hash = MCryptographyExtension.GetMethodIntegrityHash(null!);

        hash.Should().Be("INTEGRITY_CHECK_FAILED");
    }

    private sealed class NullIlMethodBody : MethodBody
    {
        public override byte[]? GetILAsByteArray() => null;
    }

    private sealed class FakeMethodBase(MethodBody? body) : MethodBase
    {
        public override MethodBody? GetMethodBody() => body;
        public override MemberTypes MemberType => MemberTypes.Method;
        public override MethodAttributes Attributes => MethodAttributes.Public;
        public override RuntimeMethodHandle MethodHandle => throw new NotSupportedException();
        public override Type? DeclaringType => typeof(FakeMethodBase);
        public override string Name => "Fake";
        public override Type? ReflectedType => typeof(FakeMethodBase);
        public override object[] GetCustomAttributes(bool inherit) => [];
        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => [];
        public override MethodImplAttributes GetMethodImplementationFlags() => MethodImplAttributes.IL;
        public override ParameterInfo[] GetParameters() => [];
        public override object? Invoke(object? obj, BindingFlags invokeAttr, Binder? binder, object?[]? parameters, System.Globalization.CultureInfo? culture) => null;
        public override bool IsDefined(Type attributeType, bool inherit) => false;
    }
}
