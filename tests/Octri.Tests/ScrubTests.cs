using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Octri.Internal;
using Xunit;

namespace Octri.Tests;

// The first half is the suite every Octri runtime carries. A change to a rule
// has to be made in all of them.
public sealed class ScrubTests : IDisposable
{
    private const string Redacted = "[redacted]";
    private readonly Receiver _receiver = new();

    public void Dispose()
    {
        TextScrubber.ResetKeys();
        ((IDisposable)_receiver).Dispose();
    }

    private async Task<JsonElement> Capture(string message, EventOptions? options = null)
    {
        var before = (await _receiver.Payloads()).Count;
        OctriMonitoring.CaptureEvent(message, options);
        return (await _receiver.Payloads()).Skip(before).Single();
    }

    private async Task<JsonElement> Context(Dictionary<string, object?> context) =>
        (await Capture("checkout failed", new EventOptions { Context = context })).GetProperty("context");

    [Fact]
    public async Task Credential_shaped_keys_are_redacted_however_they_are_spelled()
    {
        var context = await Context(new()
        {
            ["api_key"] = "sk_live_1",
            ["apiKey"] = "sk_live_2",
            ["X-API-KEY"] = "sk_live_3",
            ["stripeSecretKey"] = "sk_live_4",
            ["Authorization"] = "Bearer abc",
            ["refresh_token"] = "rt_1",
            ["cookie"] = "sid=1",
            ["orderId"] = "A-1024",
        });

        foreach (var key in new[] { "api_key", "apiKey", "X-API-KEY", "stripeSecretKey", "Authorization", "refresh_token", "cookie" })
        {
            Assert.Equal(Redacted, context.GetProperty(key).GetString());
        }

        Assert.Equal("A-1024", context.GetProperty("orderId").GetString());
    }

    [Fact]
    public async Task Nested_and_array_values_are_redacted_too()
    {
        var context = await Context(new()
        {
            ["upstream"] = new Dictionary<string, object?>
            {
                ["headers"] = new object[] { new Dictionary<string, string> { ["authorization"] = "Bearer abc" } },
            },
        });

        Assert.Equal(Redacted, context.GetProperty("upstream").GetProperty("headers")[0].GetProperty("authorization").GetString());
    }

    [Fact]
    public async Task Keys_that_merely_contain_a_scrub_word_are_not_redacted()
    {
        var context = await Context(new() { ["author"] = "ada", ["wildcard"] = "*.csv", ["discarded"] = 3 });

        Assert.Equal("""{"author":"ada","wildcard":"*.csv","discarded":3}""", context.GetRawText());
    }

    [Fact]
    public async Task Extra_scrub_fields_are_additive()
    {
        OctriMonitoring.AddScrubFields("account_number", "", "account_number");
        var context = await Context(new() { ["accountNumber"] = "12345678", ["orderId"] = "A-1024", ["password"] = "x" });

        Assert.Equal(Redacted, context.GetProperty("accountNumber").GetString());
        Assert.Equal(Redacted, context.GetProperty("password").GetString());
        Assert.Equal("A-1024", context.GetProperty("orderId").GetString());
    }

    [Theory]
    [InlineData("401 from billing: Authorization: Bearer sk_live_abc123 rejected", "401 from billing: Authorization: [redacted] rejected")]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.7Hk2 expired", "token [redacted] expired")]
    [InlineData("no account for ada@example.com", "no account for [redacted]")]
    [InlineData("charge 4242 4242 4242 4242 failed for order 1234567890123", "charge [redacted] failed for order 1234567890123")]
    public async Task Secrets_that_leaked_into_a_message_are_stripped(string message, string expected)
    {
        Assert.Equal(expected, (await Capture(message)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task An_error_message_and_its_stack_are_scrubbed()
    {
        OctriMonitoring.CaptureError(new InvalidOperationException("mail to ada@example.com bounced"));
        var error = (await _receiver.Single()).GetProperty("error");

        Assert.Equal("mail to [redacted] bounced", error.GetProperty("message").GetString());
        Assert.DoesNotContain("ada@example.com", error.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task User_id_survives_user_credentials_and_identifiers_do_not()
    {
        var payload = await Capture("profile update failed", new EventOptions
        {
            User = new Dictionary<string, object?>
            {
                ["id"] = "u_1",
                ["email"] = "ada@example.com",
                ["sessionToken"] = "st_1",
                ["customerPhone"] = "+1 555 0100",
                ["note"] = "ada@example.com",
            },
        });

        var user = payload.GetProperty("user");
        Assert.Equal("u_1", user.GetProperty("id").GetString());
        Assert.Equal(Redacted, user.GetProperty("email").GetString());
        Assert.Equal(Redacted, user.GetProperty("sessionToken").GetString());
        Assert.Equal(Redacted, user.GetProperty("customerPhone").GetString());
        Assert.Equal("ada@example.com", user.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Identifier_words_inside_longer_keys_are_redacted_and_short_ones_are_not_on_the_list()
    {
        var context = await Context(new()
        {
            ["billingAddress"] = new Dictionary<string, object?> { ["line1"] = "1 High St" },
            ["shipping_first_name"] = "Ada",
            ["avatarUrl"] = "https://cdn.example.com/a.png",
            ["queryTimeMs"] = 12,
        });

        Assert.Equal(Redacted, context.GetProperty("billingAddress").GetString());
        Assert.Equal(Redacted, context.GetProperty("shipping_first_name").GetString());
        Assert.Equal("https://cdn.example.com/a.png", context.GetProperty("avatarUrl").GetString());
        Assert.Equal(12, context.GetProperty("queryTimeMs").GetInt32());
    }

    [Fact]
    public async Task Before_send_can_edit_a_payload_and_redaction_still_runs_after_it()
    {
        OctriMonitoring.SetBeforeSend(payload =>
        {
            ((IDictionary<string, object?>)payload["context"]!)["note"] = "call ada@example.com";
            payload["apiKey"] = "sk_live_1";
            return payload;
        });
        var body = await Capture("build failed", new EventOptions { Context = new Dictionary<string, object?> { ["step"] = "compile" } });

        Assert.Equal("compile", body.GetProperty("context").GetProperty("step").GetString());
        Assert.Equal("call [redacted]", body.GetProperty("context").GetProperty("note").GetString());
        Assert.Equal(Redacted, body.GetProperty("apiKey").GetString());
    }

    [Fact]
    public async Task Before_send_returning_null_drops_the_event_and_so_does_throwing()
    {
        OctriMonitoring.SetBeforeSend(payload => (string)payload["message"]! switch
        {
            "noise" => null,
            "broken" => throw new InvalidOperationException("hook"),
            _ => payload,
        });
        OctriMonitoring.CaptureEvent("noise");
        OctriMonitoring.CaptureEvent("broken");
        OctriMonitoring.CaptureEvent("signal");

        Assert.Equal("signal", (await _receiver.Single()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Nesting_stops_at_eight_levels()
    {
        object? value = "deep";
        for (var level = 0; level < 12; level++) value = new Dictionary<string, object?> { ["next"] = value };
        var node = (await Context(new() { ["root"] = value })).GetProperty("root");

        // The payload and its context are the first two of the eight.
        var levels = 2;
        for (; node.ValueKind == JsonValueKind.Object; levels++) node = node.GetProperty("next");
        Assert.Equal("[truncated]", node.GetString());
        Assert.Equal(8, levels);
    }

    [Fact]
    public async Task A_cycle_is_marked_and_a_shared_value_is_not()
    {
        var shared = new Dictionary<string, object?> { ["id"] = 1 };
        var context = new Dictionary<string, object?> { ["first"] = shared, ["second"] = shared };
        context["self"] = context;

        Assert.Equal("""{"first":{"id":1},"second":{"id":1},"self":"[circular]"}""", (await Context(context)).GetRawText());
    }

    // ─── What .NET callers put in a context object ──────────────────────────

    public sealed record Login(string UserId, string Password);

    public readonly record struct Card(string Brand, string Cvv);

    public sealed class Session
    {
        public string Token => "tok_1";
    }

    [Fact]
    public async Task Everything_with_named_fields_is_read_as_fields()
    {
        var secret = new Dictionary<string, string> { ["password"] = "hunter2" };
        var json = JsonSerializer.Serialize(secret);
        var context = await Context(new()
        {
            ["record"] = new Login("u_1", "hunter2"),
            ["recordStruct"] = new Card("visa", "hunter2"),
            ["anonymous"] = new { Password = "hunter2", Amount = 12.5m },
            ["immutable"] = secret.ToImmutableDictionary(),
            ["pairs"] = secret.Select(pair => pair),
            ["element"] = JsonDocument.Parse(json).RootElement,
            ["node"] = JsonNode.Parse(json),
            ["elements"] = JsonDocument.Parse("""[1, "two", true, null, {"password":"hunter2"}]""").RootElement,
            ["object"] = new Session(),
        });

        Assert.DoesNotContain("hunter2", context.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("tok_1", context.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("""{"UserId":"u_1","Password":"[redacted]"}""", context.GetProperty("record").GetRawText());
        Assert.Equal("""{"Brand":"visa","Cvv":"[redacted]"}""", context.GetProperty("recordStruct").GetRawText());
        Assert.Equal("""{"Password":"[redacted]","Amount":12.5}""", context.GetProperty("anonymous").GetRawText());
        Assert.Equal("""{"password":"[redacted]"}""", context.GetProperty("immutable").GetRawText());
        Assert.Equal("""{"password":"[redacted]"}""", context.GetProperty("pairs").GetRawText());
        Assert.Equal("""{"password":"[redacted]"}""", context.GetProperty("element").GetRawText());
        Assert.Equal("""{"password":"[redacted]"}""", context.GetProperty("node").GetRawText());
        Assert.Equal("""[1,"two",true,null,{"password":"[redacted]"}]""", context.GetProperty("elements").GetRawText());
    }

    [Fact]
    public async Task Scalars_keep_their_meaning()
    {
        var id = Guid.NewGuid();
        var context = await Context(new()
        {
            ["none"] = null,
            ["yes"] = true,
            ["big"] = 9007199254740993L,
            ["money"] = 10.50m,
            ["ratio"] = 0.1,
            ["nan"] = double.NaN,
            ["when"] = new DateTimeOffset(2026, 12, 22, 9, 30, 0, 5, TimeSpan.FromHours(2)),
            ["id"] = id,
            ["day"] = DayOfWeek.Friday,
            ["url"] = new Uri("https://example.com/a?b=1"),
            ["bytes"] = new byte[] { 1, 2, 3 },
            ["text"] = "a\"b\\c\n\u0001é😀\ud83d",
        });

        Assert.Equal(
            """{"none":null,"yes":true,"big":9007199254740993,"money":10.50,"ratio":0.1,"nan":null,"when":"2026-12-22T07:30:00.005Z","id":"ID","day":"Friday","url":"https://example.com/a?b=1","bytes":"[3 bytes]","text":"a\"b\\c\n\u0001é😀\ud83d"}"""
                .Replace("ID", id.ToString(), StringComparison.Ordinal),
            context.GetRawText());
    }

    [Fact]
    public async Task An_endless_sequence_is_cut_off()
    {
        static IEnumerable<object?> Forever()
        {
            while (true) yield return 1;
        }

        Assert.Equal(1001, (await Context(new() { ["items"] = Forever() })).GetProperty("items").GetArrayLength());
    }

    // ─── The rules themselves ───────────────────────────────────────────────

    [Theory]
    [InlineData("a@b", "a@b")]
    [InlineData("a@b.c", "[redacted]")]
    [InlineData("@example.com", "@example.com")]
    [InlineData("x@y@example.com", "x@[redacted]")]
    [InlineData("a@b.c@d.e", "[redacted]@d.e")]
    [InlineData("to:ada@example.com.", "to:[redacted].")]
    [InlineData("ada@example..com", "ada@example..com")]
    [InlineData("éada@example.com,bob+1@x-y.co.uk!", "é[redacted],[redacted]!")]
    [InlineData("BEARER\tabc==", "[redacted]")]
    [InlineData("forbearer abc", "forbearer abc")]
    [InlineData("4242-4242-4242-4242", "[redacted]")]
    [InlineData("x4242424242424242", "x4242424242424242")]
    [InlineData("", "")]
    public void Free_text_rules(string value, string expected) => Assert.Equal(expected, TextScrubber.Scrub(value));

    [Fact]
    public void A_long_run_of_word_characters_costs_linear_time()
    {
        var value = new string('a', 2_000_000) + "@";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(value, TextScrubber.Scrub(value));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
    }
}
