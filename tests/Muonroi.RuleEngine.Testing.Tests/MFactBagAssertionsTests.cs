using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions;

namespace Muonroi.RuleEngine.Testing.Tests;

public class MFactBagAssertionsTests
{
    [Fact]
    public void MShould_Contain_WhenKeyExistsAndNoExpectedValue_ReturnsAssertion()
    {
        FactBag facts = new();
        facts["status"] = "approved";

        MFactBagAssertion assertion = facts.MShould().Contain("status");

        assertion.Should().NotBeNull();
    }

    [Fact]
    public void MShould_Contain_WhenKeyExistsAndExpectedValueMatches_AllowsChaining()
    {
        FactBag facts = new();
        facts["amount"] = 42;
        facts["currency"] = "USD";

        facts.MShould()
            .Contain("amount", 42)
            .Contain("currency", "USD");
    }

    [Fact]
    public void Should_Contain_WhenKeyExistsAndExpectedValueMatches_Succeeds()
    {
        FactBag facts = new();
        facts["tier"] = "gold";

        facts.Should().Contain("tier", "gold").NotContain("missing");
    }

    [Fact]
    public void MShould_Contain_WhenKeyMissing_ThrowsMInternalException()
    {
        FactBag facts = new();

        Action act = () => facts.MShould().Contain("missing");

        act.Should().Throw<MInternalException>()
            .WithMessage("*Expected fact 'missing' to exist.*");
    }

    [Fact]
    public void MShould_Contain_WhenValueDoesNotMatch_ThrowsMInternalExceptionWithActualValue()
    {
        FactBag facts = new();
        facts["count"] = 10;

        Action act = () => facts.MShould().Contain("count", 20);

        act.Should().Throw<MInternalException>()
            .WithMessage("*Expected fact 'count' to equal '20', actual '10'.*");
    }

    [Fact]
    public void MShould_Contain_WhenActualValueIsNullAndExpectedIsNotNull_ThrowsMInternalExceptionWithNullMarker()
    {
        FactBag facts = new();
        facts["note"] = null;

        Action act = () => facts.MShould().Contain("note", "expected");

        act.Should().Throw<MInternalException>()
            .WithMessage("*Expected fact 'note' to equal 'expected', actual '<null>'.*");
    }

    [Fact]
    public void MShould_Contain_WhenActualValueIsNullAndExpectedIsNull_Succeeds()
    {
        FactBag facts = new();
        facts["note"] = null;

        MFactBagAssertion assertion = facts.MShould().Contain("note");

        assertion.Should().NotBeNull();
    }

    [Fact]
    public void MShould_NotContain_WhenKeyMissing_ReturnsAssertionAndAllowsChaining()
    {
        FactBag facts = new();
        facts["existing"] = true;

        MFactBagAssertion assertion = facts.MShould()
            .NotContain("absent1")
            .NotContain("absent2");

        assertion.Should().NotBeNull();
    }

    [Fact]
    public void MShould_NotContain_WhenKeyExists_ThrowsMInternalException()
    {
        FactBag facts = new();
        facts["forbidden"] = "yes";

        Action act = () => facts.MShould().NotContain("forbidden");

        act.Should().Throw<MInternalException>()
            .WithMessage("*Expected fact 'forbidden' to not exist.*");
    }
}
