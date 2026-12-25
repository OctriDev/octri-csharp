using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using Octri.Internal;
using Xunit;

namespace Octri.Tests;

public sealed class StackFrameTests : IDisposable
{
    private readonly Receiver _receiver = new();

    public void Dispose() => ((IDisposable)_receiver).Dispose();

    private async Task<JsonElement> Report(Exception error)
    {
        OctriMonitoring.CaptureError(error);
        return (await _receiver.Single()).GetProperty("error");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw() =>
        throw new InvalidOperationException("boom"); // the culprit

    private static async Task ThrowLater()
    {
        await Task.Yield();
        Throw();
    }

    private static class Repository<T>
    {
        public static async Task<T> Load(T value)
        {
            async Task<T> Read()
            {
                await Task.Yield();
                Throw();
                return value;
            }

            Func<Task<T>> read = async () => await Read();
            return await read();
        }
    }

    [Fact]
    public async Task The_top_frame_is_the_throw_site_with_its_source()
    {
        var error = await Report((await Record.ExceptionAsync(ThrowLater))!);
        Assert.Equal("System.InvalidOperationException", error.GetProperty("name").GetString());
        Assert.Contains("StackFrameTests.Throw()", error.GetProperty("stack").GetString(), StringComparison.Ordinal);

        var frames = error.GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal("Octri.Tests.StackFrameTests.Throw", frames[0].GetProperty("function").GetString());
        Assert.EndsWith("StackFrameTests.cs", frames[0].GetProperty("filename").GetString(), StringComparison.Ordinal);
        Assert.True(frames[0].GetProperty("colno").GetInt32() > 0);
        Assert.Contains("// the culprit", frames[0].GetProperty("contextLine").GetString(), StringComparison.Ordinal);
        Assert.Equal(5, frames[0].GetProperty("preContext").GetArrayLength());
        Assert.Equal(5, frames[0].GetProperty("postContext").GetArrayLength());
        Assert.Equal("Octri.Tests.StackFrameTests.ThrowLater", frames[1].GetProperty("function").GetString());
    }

    [Fact]
    public async Task Compiler_generated_names_are_undone()
    {
        var error = await Report((await Record.ExceptionAsync(() => Repository<int>.Load(1)))!);
        var functions = error.GetProperty("frames").EnumerateArray().Select(frame => frame.GetProperty("function").GetString()).ToList();
        Assert.Equal(
            new[]
            {
                "Octri.Tests.StackFrameTests.Throw",
                "Octri.Tests.StackFrameTests.Repository.Load.Read",
                "Octri.Tests.StackFrameTests.Repository.Load.<lambda>",
                "Octri.Tests.StackFrameTests.Repository.Load",
            },
            functions.Take(4));
        Assert.DoesNotContain(functions, function => function!.Contains("MoveNext", StringComparison.Ordinal) || function.Contains("ExceptionDispatchInfo", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Acme.Orders", ".ctor", "Acme.Orders.ctor")]
    [InlineData("Acme.Orders`1+Page", "Next", "Acme.Orders.Page.Next")]
    [InlineData("Acme.Orders+<>c", "<Place>b__0_1", "Acme.Orders.Place.<lambda>")]
    [InlineData("Acme.Orders+<>c__DisplayClass3_0+<<Place>b__0>d", "MoveNext", "Acme.Orders.Place.<lambda>")]
    [InlineData("Program", "<<Main>$>g__Handle|0_1", "Program.<Main>$.Handle")]
    [InlineData(null, "Entry", "Entry")]
    public void Names(string? type, string method, string expected) => Assert.Equal(expected, StackFrames.Name(type, method));

    [Fact]
    public async Task Library_frames_carry_no_source_and_name_their_assembly()
    {
        var error = await Report(Assert.Throws<FormatException>(() => Guid.Parse("nope")));
        var top = error.GetProperty("frames")[0];
        Assert.Equal("System.Private.CoreLib.dll", top.GetProperty("filename").GetString());
        Assert.False(top.GetProperty("inApp").GetBoolean());
        Assert.False(top.TryGetProperty("lineno", out _));
        Assert.All(
            error.GetProperty("frames").EnumerateArray().Where(frame => !frame.GetProperty("inApp").GetBoolean()),
            frame => Assert.False(frame.TryGetProperty("contextLine", out _)));
    }

    [Fact]
    public void Which_code_is_yours()
    {
        Assert.False(StackFrames.InApp("System.Linq", "/src/Linq.cs"));
        Assert.False(StackFrames.InApp("Microsoft.EntityFrameworkCore", null));
        Assert.False(StackFrames.InApp("Octri", "/src/OctriMonitoring.cs"));
        Assert.True(StackFrames.InApp("Octri.Shop", "/src/Shop.cs"));
        Assert.True(StackFrames.InApp("Systematic", "/src/a.cs"));
        Assert.True(StackFrames.InApp("Acme.Orders", @"C:\src\Orders.cs"));
        Assert.False(StackFrames.InApp("Dapper", @"C:\Users\ci\.nuget\packages\dapper\2.1\SqlMapper.cs"));
        Assert.False(StackFrames.InApp("Dapper", null));
        Assert.True(StackFrames.InApp(Assembly.GetEntryAssembly()!.GetName().Name + ".Core", null));
    }

    [Fact]
    public async Task An_exception_that_was_never_thrown_reports_where_it_was_captured()
    {
        var error = await Report(new InvalidOperationException("made up"));
        Assert.Equal("Octri.Tests.StackFrameTests.Report", error.GetProperty("frames")[0].GetProperty("function").GetString());
    }

    [Fact]
    public async Task Wrappers_that_say_nothing_are_taken_off()
    {
        var wrapped = Assert.Throws<AggregateException>(() => Task.Run(Throw).Wait());
        Assert.Equal("boom", (await Report(new TargetInvocationException(wrapped))).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Recursion_is_cut_to_the_innermost_frames()
    {
        static int Down(int depth) => depth == 0 ? throw new InvalidOperationException("deep") : Down(depth - 1) + 1;
        var error = await Report(Assert.Throws<InvalidOperationException>(() => Down(500)));
        Assert.Equal(64, error.GetProperty("frames").GetArrayLength());
    }
}
