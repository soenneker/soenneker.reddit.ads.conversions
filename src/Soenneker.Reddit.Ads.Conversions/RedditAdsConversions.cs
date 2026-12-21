using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Reddit.Ads.Conversions.Abstract;
using Soenneker.Reddit.Ads.OpenApiClient.Models;
using Soenneker.Reddit.Ads.OpenApiClientUtil.Abstract;

namespace Soenneker.Reddit.Ads.Conversions;

public sealed partial class RedditAdsConversions(IRedditAdsOpenApiClientUtil clientUtil) : IRedditAdsConversions
{
    public ComponentsSchemaPixelConversionEvent CreateEvent(StandardTrackingType trackingType, string conversionId,
        DateTimeOffset? occurredAt = null, ComponentsSchemaPixelConversionEventActionSource actionSource = ComponentsSchemaPixelConversionEventActionSource.Website,
        string? customEventName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversionId);
        var conversion = new ComponentsSchemaPixelConversionEvent
        {
            EventAt = (occurredAt ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds(),
            ActionSource = actionSource,
            Type = new ComponentsSchemaPixelConversionEventType { TrackingType = trackingType, CustomEventName = customEventName },
            Metadata = new ComponentsSchemaPixelConversionEventMetadata { ConversionId = conversionId }
        };
        Validate(conversion);
        return conversion;
    }

    public ComponentsSchemaPixelConversionEventUser CreateUser(string? email = null, string? phoneNumber = null, string? externalId = null) => new()
    {
        Email = email is null ? null : Hash(CanonicalizeEmail(email)),
        PhoneNumber = phoneNumber is null ? null : HashPhone(phoneNumber),
        ExternalId = externalId is null ? null : Hash(RequireIdentifier(externalId))
    };

    public ValueTask<PostConversionEvents200Response?> Send(string pixelId, ComponentsSchemaPixelConversionEvent conversion,
        string? testId = null, CancellationToken cancellationToken = default) => SendBatch(pixelId, [conversion], testId, cancellationToken);

    public async ValueTask<PostConversionEvents200Response?> SendBatch(string pixelId, IReadOnlyCollection<ComponentsSchemaPixelConversionEvent> conversions,
        string? testId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(pixelId);
        ArgumentNullException.ThrowIfNull(conversions);
        if (conversions.Count is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(conversions), "Reddit accepts 1–1000 conversion events per request.");
        foreach (ComponentsSchemaPixelConversionEvent conversion in conversions)
            Validate(conversion);

        var client = await clientUtil.Get(cancellationToken).ConfigureAwait(false);
        return await client.Pixels[pixelId].Conversion_events.PostAsync(new PostConversionEventsRequest
        {
            Data = new PostConversionEventsRequestData { Events = conversions.ToList(), TestId = testId }
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static void Validate(ComponentsSchemaPixelConversionEvent conversion)
    {
        ArgumentNullException.ThrowIfNull(conversion);
        if (conversion.EventAt is null or <= 0)
            throw new ArgumentException("EventAt must be a positive Unix timestamp in milliseconds.", nameof(conversion));
        if (conversion.ActionSource is null || !Enum.IsDefined(conversion.ActionSource.Value))
            throw new ArgumentException("A valid action source is required.", nameof(conversion));
        if (conversion.Type?.TrackingType is null || !Enum.IsDefined(conversion.Type.TrackingType.Value))
            throw new ArgumentException("A valid tracking type is required.", nameof(conversion));
        if (conversion.Type.TrackingType == StandardTrackingType.Custom)
        {
            string? name = conversion.Type.CustomEventName;
            if (string.IsNullOrWhiteSpace(name) || name.EnumerateRunes().Count() > 64)
                throw new ArgumentException("Custom events require a name of 1–64 characters.", nameof(conversion));
        }
    }

    private static string CanonicalizeEmail(string email)
    {
        email = RequireIdentifier(email).Trim().ToLowerInvariant();
        if (!MailAddress.TryCreate(email, out MailAddress? parsed) || parsed.Address != email)
            throw new ArgumentException("Provide an email address without a display name.", nameof(email));
        int separator = email.LastIndexOf('@');
        int plus = email.AsSpan(0, separator).IndexOf('+');
        if (plus < 0 && !email.AsSpan(0, separator).Contains('.')) return email;
        int end = plus < 0 ? separator : plus;
        int localLength = end - email.AsSpan(0, end).Count('.');
        if (localLength == 0)
            throw new ArgumentException("The canonical email local part cannot be empty.", nameof(email));

        return string.Create(localLength + email.Length - separator, (email, end, separator), static (destination, state) =>
        {
            int index = 0;
            foreach (char c in state.email.AsSpan(0, state.end))
                if (c != '.')
                    destination[index++] = c;
            state.email.AsSpan(state.separator).CopyTo(destination[index..]);
        });
    }

    [GeneratedRegex(@"\s*(?:ext\.?|extension|x|#)\s*\d+\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhoneExtension();

    private static string HashPhone(string phone)
    {
        ReadOnlySpan<char> number = RequireIdentifier(phone).AsSpan().Trim();
        if (number.ContainsAny("eExX#"))
        {
            foreach (ValueMatch match in PhoneExtension().EnumerateMatches(number))
            {
                number = number[..match.Index];
                break;
            }
        }

        Span<char> digits = stackalloc char[16];
        digits[0] = '+';
        int length = 1;
        foreach (char c in number)
        {
            if (char.IsAsciiDigit(c))
            {
                if (length < digits.Length) digits[length] = c;
                length++;
            }
            else if (c is not ('+' or ' ' or '(' or ')' or '-' or '.'))
                throw new ArgumentException("Provide a phone number including its country code.", nameof(phone));
        }
        if (length is < 8 or > 16 || digits[1] == '0')
            throw new ArgumentException("Provide a phone number including its country code, with 7–15 digits.", nameof(phone));
        return Hash(digits[..length]);
    }

    private static string RequireIdentifier(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value;
    }

    private static string Hash(ReadOnlySpan<char> value)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        int length = value.Length <= 170 ? value.Length * 3 : Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> bytes = length <= 512 ? stackalloc byte[length] : (rented = ArrayPool<byte>.Shared.Rent(length));
        try
        {
            int written = Encoding.UTF8.GetBytes(value, bytes);
            SHA256.HashData(bytes[..written], digest);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }
}
