using System.Text;
using PaymentsLedger.Domain.Ledger;
using PaymentsLedger.Domain.Settlements;

namespace PaymentsLedger.UnitTests.Settlements;

public class SettlementFileTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 20, 12, 0, 0, TimeSpan.Zero);

    private const string Header = "gateway_reference,type,gross_amount,fee_amount,net_amount,currency,settled_at";
    private const string Charge = "ch_1,charge,10000,250,9750,BRL,2027-01-15T12:00:00Z";

    [Theory]
    [InlineData("\n", "")]
    [InlineData("\n", "\n")]
    [InlineData("\r\n", "\r\n")]
    public void Reads_charges_and_refunds(string newLine, string end)
    {
        var file = Parse(string.Join(newLine, Header, Charge, "re_1,refund,3000,50,-3050,USD,2027-01-16T09:30:00-03:00") + end);

        Assert.Empty(file.Errors);
        Assert.Equal(
            [
                new SettlementEntry(2, "ch_1", SettlementLineType.Charge, 10_000, 250, Currency.BRL,
                    new DateTimeOffset(2027, 1, 15, 12, 0, 0, TimeSpan.Zero)),
                new SettlementEntry(3, "re_1", SettlementLineType.Refund, 3_000, 50, Currency.USD,
                    new DateTimeOffset(2027, 1, 16, 12, 30, 0, TimeSpan.Zero))
            ],
            file.Entries);
        Assert.Equal([9_750, -3_050], file.Entries.Select(entry => entry.NetAmount));
    }

    [Fact]
    public void Ignores_a_byte_order_mark() => Assert.Single(Parse($"\uFEFF{Header}\n{Charge}").Entries);

    [Fact]
    public void Accepts_a_fee_larger_than_the_amount() =>
        Assert.Empty(Parse($"{Header}\nch_1,charge,10,30,-20,BRL,2027-01-15T12:00:00Z").Errors);

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData(Charge)]
    [InlineData("type,gateway_reference,gross_amount,fee_amount,net_amount,currency,settled_at\n" + Charge)]
    [InlineData(Header)]
    [InlineData(Header + "\n")]
    public void Rejects_a_file_without_the_header_or_without_lines(string text)
    {
        var file = Parse(text);

        Assert.NotEmpty(file.Errors);
        Assert.Empty(file.Entries);
    }

    [Theory]
    [InlineData("ch_1,charge,10000,250,9750,BRL")]
    [InlineData("ch_1,charge,10000,250,9750,BRL,2027-01-15T12:00:00Z,extra")]
    [InlineData(",charge,10000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch 1,charge,10000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("\"ch_1\",charge,10000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_\0,charge,10000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,Charge,10000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,1,10000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,-10000,250,-10250,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,-250,10250,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,100.00,2.50,97.50,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9751,BRL,2027-01-15T12:00:00Z")]
    [InlineData("re_1,refund,3000,50,-2950,BRL,2027-01-15T12:00:00Z")]
    [InlineData("re_1,refund,3000,0,3000,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,9223372036854775807,0,9223372036854775807,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,99999999999999999999,0,1,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9750,EUR,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9750,brl,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9750,1,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9750,BRL,2027-01-15T12:00:00")]
    [InlineData("ch_1,charge,10000,250,9750,BRL,15/01/2027")]
    [InlineData("ch_1,charge,10000,250,9750,BRL,2027-02-30T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9750,BRL,0001-01-01T00:00:00Z")]
    [InlineData("ch_1,charge,10000,250,9750,BRL,2027-01-21T12:00:01Z")]
    [InlineData("ch_1,charge,010000,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000\0,250,9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,10000,250,+9750,BRL,2027-01-15T12:00:00Z")]
    [InlineData("ch_1,charge,0,0,-0,BRL,2027-01-15T12:00:00Z")]
    [InlineData("")]
    public void Rejects_the_whole_file_because_of_one_line(string line)
    {
        var file = Parse($"{Header}\n{Charge}\n{line}\n{Charge}");

        Assert.Equal(3, Assert.Single(file.Errors).LineNumber);
        Assert.Empty(file.Entries);
    }

    [Fact]
    public void Rejects_text_that_is_not_utf8()
    {
        byte[] content = [.. Encoding.UTF8.GetBytes($"{Header}\n"), 0xFF, 0xFE];

        Assert.NotEmpty(SettlementFile.Parse(content, Now).Errors);
    }

    [Fact]
    public void Limits_how_many_errors_are_listed()
    {
        var file = Parse($"{Header}\n{string.Join('\n', Enumerable.Repeat("wrong", 1_000))}");

        Assert.Equal(SettlementFile.MaxErrors, file.Errors.Count);
    }

    private static SettlementFile Parse(string text) => SettlementFile.Parse(Encoding.UTF8.GetBytes(text), Now);
}
