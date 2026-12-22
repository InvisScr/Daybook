using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Daybook.Security;

public sealed class PasswordRecipe
{
    public int Length { get; set; } = 20;
    public bool Lowercase { get; set; } = true;
    public bool Uppercase { get; set; } = true;
    public bool Digits { get; set; } = true;
    public bool Symbols { get; set; } = true;

    /// <summary>Drops 0/O/1/l/I and similar, for passwords that get read aloud or retyped.</summary>
    public bool AvoidAmbiguous { get; set; }
}

public static class PasswordGenerator
{
    private const string Lower = "abcdefghijklmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Digit = "0123456789";
    private const string Symbol = "!@#$%^&*()-_=+[]{};:,.?/";
    private const string Ambiguous = "0O1lI|`'\";:,.";

    /// <summary>
    /// Generates a password using the OS CSPRNG. Guarantees at least one
    /// character from every enabled class, then shuffles so the guaranteed
    /// characters do not sit in predictable positions.
    /// </summary>
    public static string Generate(PasswordRecipe recipe)
    {
        var pools = new List<string>();
        if (recipe.Lowercase) pools.Add(Lower);
        if (recipe.Uppercase) pools.Add(Upper);
        if (recipe.Digits) pools.Add(Digit);
        if (recipe.Symbols) pools.Add(Symbol);

        // Never hand back an empty string: fall back to a sane default.
        if (pools.Count == 0) pools.Add(Lower + Upper + Digit);

        if (recipe.AvoidAmbiguous)
        {
            pools = pools
                .Select(p => new string(p.Where(c => !Ambiguous.Contains(c)).ToArray()))
                .Where(p => p.Length > 0)
                .ToList();
            if (pools.Count == 0) pools.Add(Lower);
        }

        var all = string.Concat(pools);
        var length = Math.Max(recipe.Length, pools.Count);
        var chars = new char[length];

        // One from each class first, so the result always satisfies the recipe.
        for (var i = 0; i < pools.Count; i++)
            chars[i] = Pick(pools[i]);
        for (var i = pools.Count; i < length; i++)
            chars[i] = Pick(all);

        Shuffle(chars);
        return new string(chars);
    }

    private static char Pick(string pool) => pool[RandomNumberGenerator.GetInt32(pool.Length)];

    /// <summary>Fisher-Yates using the CSPRNG for the swap indices.</summary>
    private static void Shuffle(char[] items)
    {
        for (var i = items.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    /// <summary>
    /// Rough entropy estimate in bits, based on the character classes actually
    /// present. This flatters passwords built from dictionary words, so treat
    /// it as a nudge rather than a guarantee.
    /// </summary>
    public static double EstimateBits(string password)
    {
        if (string.IsNullOrEmpty(password)) return 0;

        var lower = password.Trim().ToLowerInvariant();
        if (lower.Length < 8 || lower.Distinct().Take(4).Count() < 4
            || lower.StartsWith("password", StringComparison.Ordinal)
            || lower.StartsWith("qwerty", StringComparison.Ordinal)
            || lower.StartsWith("123456", StringComparison.Ordinal)
            || lower.StartsWith("letmein", StringComparison.Ordinal)) return 10;
        for (var width = 1; width <= lower.Length / 2 && width <= 24; width++)
            if (lower.AsSpan(width).SequenceEqual(lower.AsSpan(0, lower.Length - width))) return 10;

        var space = 0;
        if (password.Any(char.IsLower)) space += 26;
        if (password.Any(char.IsUpper)) space += 26;
        if (password.Any(char.IsDigit)) space += 10;
        if (password.Any(c => !char.IsLetterOrDigit(c))) space += 32;
        if (space == 0) return 0;

        // Repeated characters add far less than a fresh pick, so count distinct
        // characters toward the effective length.
        var distinct = password.Distinct().Count();
        var effective = password.Length * 0.75 + distinct * 0.25;
        return effective * Math.Log2(space);
    }

    public static string DescribeStrength(string password)
    {
        var bits = EstimateBits(password);
        return bits switch
        {
            < 40 => "Weak",
            < 60 => "Fair",
            < 80 => "Strong",
            _ => "Very strong",
        };
    }
}
