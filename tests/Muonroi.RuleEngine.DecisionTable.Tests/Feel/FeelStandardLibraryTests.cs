using System.Collections;
using FluentAssertions;
using Muonroi.RuleEngine.DecisionTable.Feel;

namespace Muonroi.RuleEngine.DecisionTable.Tests.Feel;

public sealed class FeelStandardLibraryTests
{
    [Fact]
    public void TryCall_UnknownFunction_ReturnsFalseAndNull()
    {
        bool ok = FeelStandardLibrary.TryCall("non_existent_fn", [], out object? result);

        ok.Should().BeFalse();
        result.Should().BeNull();
    }

    [Fact]
    public void TryCall_DateAndTimeFunctions_WorkForAllOverloads()
    {
        FeelStandardLibrary.TryCall("today", [], out object? today).Should().BeTrue();
        today.Should().BeOfType<DateTime>();

        FeelStandardLibrary.TryCall("now", [], out object? now).Should().BeTrue();
        now.Should().BeOfType<DateTime>();

        FeelStandardLibrary.TryCall("days", [3], out object? days).Should().BeTrue();
        days.Should().Be(TimeSpan.FromDays(3));

        FeelStandardLibrary.TryCall("years", [2L], out object? years).Should().BeTrue();
        years.Should().Be(TimeSpan.FromDays(730));

        FeelStandardLibrary.TryCall("date", ["2025-03-15"], out object? d1).Should().BeTrue();
        d1.Should().Be(new DateOnly(2025, 3, 15));

        FeelStandardLibrary.TryCall("date", [2025, 3, 15], out object? d2).Should().BeTrue();
        d2.Should().Be(new DateOnly(2025, 3, 15));

        FeelStandardLibrary.TryCall("time", ["14:30:45"], out object? t1).Should().BeTrue();
        t1.Should().Be(new TimeOnly(14, 30, 45));

        FeelStandardLibrary.TryCall("time", [14, 30, 45], out object? t2).Should().BeTrue();
        t2.Should().Be(new TimeOnly(14, 30, 45));

        FeelStandardLibrary.TryCall("date and time", ["2025-03-15T14:30:00Z"], out object? dt1).Should().BeTrue();
        dt1.Should().BeOfType<DateTime>();

        FeelStandardLibrary.TryCall("date_and_time", ["2025-03-15", "14:30:00"], out object? dt2).Should().BeTrue();
        dt2.Should().Be(new DateTime(2025, 3, 15, 14, 30, 0, DateTimeKind.Utc));

        FeelStandardLibrary.TryCall("duration", ["P2DT3H"], out object? dur1).Should().BeTrue();
        dur1.Should().Be(new TimeSpan(2, 3, 0, 0));

        FeelStandardLibrary.TryCall("days_and_time_duration", ["PT45M"], out object? dur2).Should().BeTrue();
        dur2.Should().Be(TimeSpan.FromMinutes(45));

        FeelStandardLibrary.TryCall("years_and_months_duration", ["2024-01-01", "2026-04-01"], out object? ym).Should().BeTrue();
        ym.Should().Be(27);

        FeelStandardLibrary.TryCall("day_of_week", ["2025-03-15"], out object? dow).Should().BeTrue();
        dow.Should().Be("Saturday");

        FeelStandardLibrary.TryCall("day_of_year", ["2025-01-10"], out object? doy).Should().BeTrue();
        doy.Should().Be(10d);

        FeelStandardLibrary.TryCall("week_of_year", ["2025-01-10"], out object? woy).Should().BeTrue();
        woy.Should().Be(2d);

        FeelStandardLibrary.TryCall("month_of_year", ["2025-07-10"], out object? moy).Should().BeTrue();
        moy.Should().Be(7d);

        FeelStandardLibrary.TryCall("year", ["2025-07-10"], out object? yr).Should().BeTrue();
        yr.Should().Be(2025d);
    }

    [Fact]
    public void TryCall_ListFunctions_CoverAllOperationsAndEdgeCases()
    {
        object?[] nums = [1d, 2d, 3d, 2d];
        ArrayList nonGeneric = new() { 10, 20, 30 };

        FeelStandardLibrary.TryCall("list_contains", [nums, 2d], out object? containsTrue).Should().BeTrue();
        containsTrue.Should().Be(true);
        FeelStandardLibrary.TryCall("list contains", [nums, 99d], out object? containsFalse).Should().BeTrue();
        containsFalse.Should().Be(false);

        FeelStandardLibrary.TryCall("count", [nums], out object? count).Should().BeTrue();
        count.Should().Be(4d);
        FeelStandardLibrary.TryCall("count", [null], out object? countNull).Should().BeTrue();
        countNull.Should().Be(0d);
        FeelStandardLibrary.TryCall("count", ["hello"], out object? countStr).Should().BeTrue();
        countStr.Should().Be(1d);
        FeelStandardLibrary.TryCall("count", [42], out object? countScalar).Should().BeTrue();
        countScalar.Should().Be(1d);
        FeelStandardLibrary.TryCall("count", [nonGeneric], out object? countNonGen).Should().BeTrue();
        countNonGen.Should().Be(3d);

        FeelStandardLibrary.TryCall("min", [nums], out object? min).Should().BeTrue();
        min.Should().Be(1d);
        FeelStandardLibrary.TryCall("min", [Array.Empty<object?>()], out object? minEmpty).Should().BeTrue();
        minEmpty.Should().Be(0d);

        FeelStandardLibrary.TryCall("max", [nums], out object? max).Should().BeTrue();
        max.Should().Be(3d);
        FeelStandardLibrary.TryCall("max", [Array.Empty<object?>()], out object? maxEmpty).Should().BeTrue();
        maxEmpty.Should().Be(0d);

        FeelStandardLibrary.TryCall("sum", [new object?[] { 1f, 2m, 3, 4L, "5.5", "bad", null }], out object? sum).Should().BeTrue();
        sum.Should().Be(15.5d);

        FeelStandardLibrary.TryCall("mean", [nums], out object? mean).Should().BeTrue();
        mean.Should().Be(2d);
        FeelStandardLibrary.TryCall("mean", [Array.Empty<object?>()], out object? meanEmpty).Should().BeTrue();
        meanEmpty.Should().Be(0d);

        FeelStandardLibrary.TryCall("all", [new object?[] { true, "true", "yes", 1d }], out object? allTrue).Should().BeTrue();
        allTrue.Should().Be(true);
        FeelStandardLibrary.TryCall("all", [new object?[] { true, null }], out object? allFalse).Should().BeTrue();
        allFalse.Should().Be(false);

        FeelStandardLibrary.TryCall("any", [new object?[] { false, "false", "", 0d, 2d }], out object? anyTrue).Should().BeTrue();
        anyTrue.Should().Be(true);
        FeelStandardLibrary.TryCall("any", [new object?[] { false, "false", " ", 0d, null }], out object? anyFalse).Should().BeTrue();
        anyFalse.Should().Be(false);

        FeelStandardLibrary.TryCall("sublist", [nums, 2], out object? sub1).Should().BeTrue();
        ((object?[])sub1!).Should().Equal(2d, 3d, 2d);
        FeelStandardLibrary.TryCall("sublist", [nums, 2, 2], out object? sub2).Should().BeTrue();
        ((object?[])sub2!).Should().Equal(2d, 3d);

        FeelStandardLibrary.TryCall("append", [nums, 9d], out object? appended).Should().BeTrue();
        ((object?[])appended!).Should().Equal(1d, 2d, 3d, 2d, 9d);

        FeelStandardLibrary.TryCall("concatenate", [new object?[] { 1d }, new object?[] { 2d, 3d }], out object? concat).Should().BeTrue();
        ((object?[])concat!).Should().Equal(1d, 2d, 3d);

        FeelStandardLibrary.TryCall("insert_before", [new object?[] { 1d, 3d }, 2, 2d], out object? inserted).Should().BeTrue();
        ((object?[])inserted!).Should().Equal(1d, 2d, 3d);
        FeelStandardLibrary.TryCall("insert_before", [new object?[] { 1d }, 10, 9d], out object? insertedEnd).Should().BeTrue();
        ((object?[])insertedEnd!).Should().Equal(1d, 9d);

        FeelStandardLibrary.TryCall("remove", [new object?[] { 1d, 2d, 3d }, 2], out object? removed).Should().BeTrue();
        ((object?[])removed!).Should().Equal(1d, 3d);
        FeelStandardLibrary.TryCall("remove", [new object?[] { 1d, 2d }, 10], out object? removedOutOfRange).Should().BeTrue();
        ((object?[])removedOutOfRange!).Should().Equal(1d, 2d);

        FeelStandardLibrary.TryCall("reverse", [new object?[] { 1d, 2d, 3d }], out object? reversed).Should().BeTrue();
        ((object?[])reversed!).Should().Equal(3d, 2d, 1d);

        FeelStandardLibrary.TryCall("index_of", [nums, 2d], out object? idx).Should().BeTrue();
        ((double[])idx!).Should().Equal(2d, 4d);

        FeelStandardLibrary.TryCall("union", [new object?[] { 1d, 2d }, new object?[] { 2d, 3d }], out object? union).Should().BeTrue();
        ((object?[])union!).Should().Equal(1d, 2d, 3d);

        FeelStandardLibrary.TryCall("distinct_values", [nums], out object? distinct).Should().BeTrue();
        ((object?[])distinct!).Should().Equal(1d, 2d, 3d);

        object? nested = new object?[] { 1d, new object?[] { "a", null, new object?[] { 2d } }, 3d };
        FeelStandardLibrary.TryCall("flatten", [nested], out object? flat).Should().BeTrue();
        ((object?[])flat!).Should().Equal(1d, "a", 2d, 3d);

        FeelStandardLibrary.TryCall("sort", [new object?[] { 3d, 1d, 2d }], out object? sorted).Should().BeTrue();
        ((object?[])sorted!).Should().Equal(1d, 2d, 3d);
    }

    [Fact]
    public void TryCall_StringMathBooleanAndContextFunctions_CoverAllBranches()
    {
        FeelStandardLibrary.TryCall("string", [123], out object? str).Should().BeTrue();
        str.Should().Be("123");
        FeelStandardLibrary.TryCall("string", [null], out object? strNull).Should().BeTrue();
        strNull.Should().Be(string.Empty);

        FeelStandardLibrary.TryCall("string_length", ["hello"], out object? len).Should().BeTrue();
        len.Should().Be(5d);

        FeelStandardLibrary.TryCall("substring", ["abcdef", 2], out object? subNoLen).Should().BeTrue();
        subNoLen.Should().Be("bcdef");
        FeelStandardLibrary.TryCall("substring", ["abcdef", 2, 3], out object? subWithLen).Should().BeTrue();
        subWithLen.Should().Be("bcd");
        FeelStandardLibrary.TryCall("substring", ["abc", 10], out object? subPastEnd).Should().BeTrue();
        subPastEnd.Should().Be(string.Empty);

        FeelStandardLibrary.TryCall("upper", ["abc"], out object? up1).Should().BeTrue();
        up1.Should().Be("ABC");
        FeelStandardLibrary.TryCall("upper_case", ["abc"], out object? up2).Should().BeTrue();
        up2.Should().Be("ABC");
        FeelStandardLibrary.TryCall("lower", ["ABC"], out object? lo1).Should().BeTrue();
        lo1.Should().Be("abc");
        FeelStandardLibrary.TryCall("lower_case", ["ABC"], out object? lo2).Should().BeTrue();
        lo2.Should().Be("abc");

        FeelStandardLibrary.TryCall("substring_before", ["foo-bar", "-"], out object? sbFound).Should().BeTrue();
        sbFound.Should().Be("foo");
        FeelStandardLibrary.TryCall("substring_before", ["foobar", "-"], out object? sbMissing).Should().BeTrue();
        sbMissing.Should().Be(string.Empty);

        FeelStandardLibrary.TryCall("substring_after", ["foo-bar", "-"], out object? saFound).Should().BeTrue();
        saFound.Should().Be("bar");
        FeelStandardLibrary.TryCall("substring_after", ["foobar", "-"], out object? saMissing).Should().BeTrue();
        saMissing.Should().Be(string.Empty);

        FeelStandardLibrary.TryCall("replace", ["Hello World", "world", "FEEL", "i"], out object? repI).Should().BeTrue();
        repI.Should().Be("Hello FEEL");
        FeelStandardLibrary.TryCall("replace", ["Hello World", "world", "FEEL"], out object? repCase).Should().BeTrue();
        repCase.Should().Be("Hello World");

        FeelStandardLibrary.TryCall("contains", ["Hello World", "world"], out object? cont).Should().BeTrue();
        cont.Should().Be(true);
        FeelStandardLibrary.TryCall("starts_with", ["Hello World", "hello"], out object? sw).Should().BeTrue();
        sw.Should().Be(true);
        FeelStandardLibrary.TryCall("ends_with", ["Hello World", "WORLD"], out object? ew).Should().BeTrue();
        ew.Should().Be(true);

        FeelStandardLibrary.TryCall("matches", ["Abc123", "^abc\\d+$", "i"], out object? m1).Should().BeTrue();
        m1.Should().Be(true);
        FeelStandardLibrary.TryCall("matches", ["Abc123", "^abc\\d+$"], out object? m2).Should().BeTrue();
        m2.Should().Be(false);

        FeelStandardLibrary.TryCall("split", ["a,b,c", ","], out object? sp).Should().BeTrue();
        ((string[])sp!).Should().Equal("a", "b", "c");

        FeelStandardLibrary.TryCall("decimal", [3.14159, 2], out object? dec).Should().BeTrue();
        dec.Should().Be(3.14);
        FeelStandardLibrary.TryCall("floor", [3.9], out object? fl).Should().BeTrue();
        fl.Should().Be(3d);
        FeelStandardLibrary.TryCall("ceiling", [3.1], out object? cl).Should().BeTrue();
        cl.Should().Be(4d);
        FeelStandardLibrary.TryCall("abs", [-7.5], out object? ab).Should().BeTrue();
        ab.Should().Be(7.5);
        FeelStandardLibrary.TryCall("modulo", [10, 3], out object? mod).Should().BeTrue();
        mod.Should().Be(1d);
        FeelStandardLibrary.TryCall("sqrt", [16], out object? sq).Should().BeTrue();
        sq.Should().Be(4d);
        FeelStandardLibrary.TryCall("log", [Math.E], out object? lg).Should().BeTrue();
        ((double)lg!).Should().BeApproximately(1d, 1e-9);
        FeelStandardLibrary.TryCall("exp", [1], out object? ex).Should().BeTrue();
        ((double)ex!).Should().BeApproximately(Math.E, 1e-9);
        FeelStandardLibrary.TryCall("odd", [5], out object? oddTrue).Should().BeTrue();
        oddTrue.Should().Be(true);
        FeelStandardLibrary.TryCall("odd", [4], out object? oddFalse).Should().BeTrue();
        oddFalse.Should().Be(false);
        FeelStandardLibrary.TryCall("even", [4], out object? evenTrue).Should().BeTrue();
        evenTrue.Should().Be(true);
        FeelStandardLibrary.TryCall("even", [5], out object? evenFalse).Should().BeTrue();
        evenFalse.Should().Be(false);

        FeelStandardLibrary.TryCall("is", [5, 5], out object? isEq).Should().BeTrue();
        isEq.Should().Be(true);
        FeelStandardLibrary.TryCall("not", [false], out object? notF).Should().BeTrue();
        notF.Should().Be(true);

        IDictionary<string, object?> nullableDict = new Dictionary<string, object?> { ["a"] = 1, ["b"] = null };
        IDictionary<string, object> nonNullableDict = new Dictionary<string, object> { ["x"] = "val" };

        FeelStandardLibrary.TryCall("get_entries", [nullableDict], out object? e1).Should().BeTrue();
        ((Dictionary<string, object?>[])e1!).Should().HaveCount(2);
        FeelStandardLibrary.TryCall("get_entries", [nonNullableDict], out object? e2).Should().BeTrue();
        ((Dictionary<string, object?>[])e2!).Should().HaveCount(1);
        FeelStandardLibrary.TryCall("get_entries", ["not-a-dict"], out object? e3).Should().BeTrue();
        ((object[])e3!).Should().BeEmpty();

        FeelStandardLibrary.TryCall("get_value", [nullableDict, "a"], out object? v1).Should().BeTrue();
        v1.Should().Be(1);
        FeelStandardLibrary.TryCall("get_value", [nullableDict, "missing"], out object? v1Missing).Should().BeFalse();
        v1Missing.Should().BeNull();
        FeelStandardLibrary.TryCall("get_value", [nonNullableDict, "x"], out object? v2).Should().BeTrue();
        v2.Should().Be("val");
        FeelStandardLibrary.TryCall("get_value", [nonNullableDict, "missing"], out object? v2Missing).Should().BeFalse();
        v2Missing.Should().BeNull();
        FeelStandardLibrary.TryCall("get_value", ["not-a-dict", "x"], out object? v3).Should().BeFalse();
        v3.Should().BeNull();
    }

    [Fact]
    public void FeelValues_And_FeelParser_ExposeExpectedTypesAndValues()
    {
        FeelNull fNull = new();
        fNull.Type.Should().Be(FeelType.Null);
        fNull.Value.Should().BeNull();

        FeelNumber fNum = new(42.5);
        fNum.Type.Should().Be(FeelType.Number);
        fNum.Value.Should().Be(42.5);

        FeelString fStr = new("abc");
        fStr.Type.Should().Be(FeelType.String);
        fStr.Value.Should().Be("abc");

        FeelBoolean fBool = new(true);
        fBool.Type.Should().Be(FeelType.Boolean);
        fBool.Value.Should().Be(true);

        DateOnly d = new(2025, 1, 2);
        FeelDate fDate = new(d);
        fDate.Type.Should().Be(FeelType.Date);
        fDate.Value.Should().Be(d);

        TimeOnly t = new(9, 30);
        FeelTime fTime = new(t);
        fTime.Type.Should().Be(FeelType.Time);
        fTime.Value.Should().Be(t);

        DateTime dt = new(2025, 1, 2, 9, 30, 0, DateTimeKind.Utc);
        FeelDateTime fDateTime = new(dt);
        fDateTime.Type.Should().Be(FeelType.DateTime);
        fDateTime.Value.Should().Be(dt);

        TimeSpan dur = TimeSpan.FromHours(2);
        FeelDuration fDur = new(dur);
        fDur.Type.Should().Be(FeelType.Duration);
        fDur.Value.Should().Be(dur);

        FeelValue[] items = [fNum, fStr];
        FeelList fList = new(items);
        fList.Type.Should().Be(FeelType.List);
        fList.Value.Should().BeSameAs(items);

        Dictionary<string, FeelValue> entries = new() { ["k"] = fStr };
        FeelContext fCtx = new(entries);
        fCtx.Type.Should().Be(FeelType.Context);
        fCtx.Value.Should().BeSameAs(entries);

        FeelRange fRange = new(new FeelNumber(1), new FeelNumber(10), true, false);
        fRange.Type.Should().Be(FeelType.Range);
        fRange.Value.Should().Be((fRange.Start, fRange.End, true, false));

        object? parsed = FeelParser.Parse("a + b", new Dictionary<string, object> { ["a"] = 2, ["b"] = 3 });
        parsed.Should().Be(5d);
    }
}
