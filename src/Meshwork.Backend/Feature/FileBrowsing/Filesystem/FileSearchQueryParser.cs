#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Meshwork.Backend.Feature.FileBrowsing.Filesystem;

public sealed class CompiledSearchQuery
{
	public CompiledSearchQuery(string whereClause, IReadOnlyList<(string Name, object Value)> parameters)
	{
		WhereClause = whereClause;
		Parameters = parameters;
	}

	public string WhereClause { get; }
	public IReadOnlyList<(string Name, object Value)> Parameters { get; }
}

/// <summary>
/// Parameterized SQLite query parser for Meshwork shared file search.
/// Supports bare terms, quoted phrases, implicit/explicit AND, OR / |,
/// negation (-term / NOT term), parenthesized groups (capped at MaxParenDepth),
/// and field filters: name/filename, type/filetype, size/filesize/length, sha1/sha, infohash.
/// </summary>
public static class FileSearchQueryParser
{
	public const int MaxParenDepth = 32;

	private enum TokenKind
	{
		Term,
		Quoted,
		LParen,
		RParen,
		And,
		Or,
		Not
	}

	private readonly record struct Token(TokenKind Kind, string Value);

	public static CompiledSearchQuery? Parse(string? query)
	{
		if (string.IsNullOrWhiteSpace(query)) {
			return null;
		}

		var tokens = Tokenize(query);
		if (tokens.Count == 0) {
			return null;
		}

		var parser = new Parser(tokens);
		return parser.Parse();
	}

	private static List<Token> Tokenize(string input)
	{
		var tokens = new List<Token>();
		var i = 0;
		var len = input.Length;

		while (i < len) {
			var c = input[i];
			if (char.IsWhiteSpace(c)) {
				i++;
				continue;
			}

			if (c == '(') {
				tokens.Add(new Token(TokenKind.LParen, "("));
				i++;
				continue;
			}

			if (c == ')') {
				tokens.Add(new Token(TokenKind.RParen, ")"));
				i++;
				continue;
			}

			if (c == '|') {
				tokens.Add(new Token(TokenKind.Or, "|"));
				i++;
				continue;
			}

			if (c == '-' && i + 1 < len && !char.IsWhiteSpace(input[i + 1]) && input[i + 1] != ')') {
				tokens.Add(new Token(TokenKind.Not, "-"));
				i++;
				continue;
			}

			if (c == '"') {
				var sb = new StringBuilder();
				i++; // skip opening quote
				while (i < len && input[i] != '"') {
					if (input[i] == '\\' && i + 1 < len) {
						i++;
					}
					sb.Append(input[i]);
					i++;
				}
				if (i < len && input[i] == '"') {
					i++; // skip closing quote
				}
				if (sb.Length > 0) {
					tokens.Add(new Token(TokenKind.Quoted, sb.ToString()));
				}
				continue;
			}

			// Bare term (may include a field: prefix with a quoted value, e.g. name:"foo bar")
			var term = new StringBuilder();
			while (i < len && !char.IsWhiteSpace(input[i]) && input[i] != '(' && input[i] != ')' && input[i] != '|') {
				if (input[i] == '"') {
					i++;
					while (i < len && input[i] != '"') {
						if (input[i] == '\\' && i + 1 < len) {
							i++;
						}
						term.Append(input[i]);
						i++;
					}
					if (i < len && input[i] == '"') {
						i++;
					}
				} else {
					term.Append(input[i]);
					i++;
				}
			}

			var word = term.ToString();
			if (word.Length == 0) {
				continue;
			}

			if (word.Equals("OR", StringComparison.OrdinalIgnoreCase)) {
				tokens.Add(new Token(TokenKind.Or, word));
			} else if (word.Equals("AND", StringComparison.OrdinalIgnoreCase)) {
				tokens.Add(new Token(TokenKind.And, word));
			} else if (word.Equals("NOT", StringComparison.OrdinalIgnoreCase)) {
				tokens.Add(new Token(TokenKind.Not, word));
			} else {
				tokens.Add(new Token(TokenKind.Term, word));
			}
		}

		return tokens;
	}

	private sealed class Parser
	{
		private readonly List<Token> _tokens;
		private readonly List<(string Name, object Value)> _parameters = new();
		private int _pos;
		private int _parenDepth;

		public Parser(List<Token> tokens)
		{
			_tokens = tokens;
		}

		public CompiledSearchQuery? Parse()
		{
			var expr = ParseOr();
			// If there are stray closing parens followed by more terms, consume them as AND terms
			while (_pos < _tokens.Count) {
				if (_tokens[_pos].Kind == TokenKind.RParen) {
					_pos++;
					continue;
				}
				var next = ParseOr();
				if (next != null) {
					expr = expr == null ? next : $"({expr} AND {next})";
				} else {
					_pos++;
				}
			}

			return string.IsNullOrWhiteSpace(expr)
				? null
				: new CompiledSearchQuery(expr, _parameters);
		}

		private string? ParseOr()
		{
			var left = ParseAnd();
			while (_pos < _tokens.Count && _tokens[_pos].Kind == TokenKind.Or) {
				_pos++;
				var right = ParseAnd();
				if (left != null && right != null) {
					left = $"({left} OR {right})";
				} else {
					left ??= right;
				}
			}
			return left;
		}

		private string? ParseAnd()
		{
			var parts = new List<string>();
			while (_pos < _tokens.Count) {
				var kind = _tokens[_pos].Kind;
				if (kind == TokenKind.Or || kind == TokenKind.RParen) {
					break;
				}
				if (kind == TokenKind.And) {
					_pos++;
					continue;
				}

				var item = ParseUnary();
				if (item != null) {
					parts.Add(item);
				}
			}

			if (parts.Count == 0) {
				return null;
			}
			return parts.Count == 1 ? parts[0] : $"({string.Join(" AND ", parts)})";
		}

		private string? ParseUnary()
		{
			if (_pos >= _tokens.Count) {
				return null;
			}

			var negated = false;
			while (_pos < _tokens.Count && _tokens[_pos].Kind == TokenKind.Not) {
				negated = !negated;
				_pos++;
			}

			var primary = ParsePrimary();
			if (primary == null) {
				return null;
			}
			return negated ? $"(NOT ({primary}))" : primary;
		}

		private string? ParsePrimary()
		{
			if (_pos >= _tokens.Count) {
				return null;
			}

			var tok = _tokens[_pos];
			if (tok.Kind == TokenKind.LParen) {
				// Skip excessive nesting iteratively to prevent stack overflow
				if (_parenDepth >= MaxParenDepth) {
					while (_pos < _tokens.Count && _tokens[_pos].Kind == TokenKind.LParen) {
						_pos++;
					}
					var inner = ParseOr();
					while (_pos < _tokens.Count && _tokens[_pos].Kind == TokenKind.RParen) {
						_pos++;
					}
					return inner;
				}

				_pos++;
				_parenDepth++;
				var expr = ParseOr();
				_parenDepth--;
				if (_pos < _tokens.Count && _tokens[_pos].Kind == TokenKind.RParen) {
					_pos++;
				}
				return expr != null ? $"({expr})" : null;
			}

			if (tok.Kind == TokenKind.Quoted) {
				_pos++;
				return BuildNameLike(tok.Value, negated: false);
			}

			if (tok.Kind == TokenKind.Term) {
				_pos++;
				return BuildTerm(tok.Value);
			}

			return null;
		}

		private string BuildTerm(string raw)
		{
			if (TrySplitField(raw, out var field, out var op, out var value)) {
				switch (field) {
					case "name":
					case "filename":
						return BuildNameLike(value, negated: op == "!=");

					case "type":
					case "filetype": {
						var v = value.Trim().ToLowerInvariant();
						var code = (v == "d" || v == "dir" || v == "directory" || v == "folder") ? "D" : "F";
						var p = AddParam(code);
						return op == "!="
							? $"directoryitems.type != {p}"
							: $"directoryitems.type = {p}";
					}

					case "size":
					case "filesize":
					case "length":
						if (TryParseSize(value, out var bytes)) {
							var p = AddParam(bytes);
							var sqlOp = op switch {
								">" => ">",
								">=" => ">=",
								"<" => "<",
								"<=" => "<=",
								"!=" => "!=",
								_ => "="
							};
							return $"directoryitems.length {sqlOp} {p}";
						}
						// Invalid number: match nothing rather than crashing
						return "1 = 0";

					case "sha1":
					case "sha": {
						var p = AddParam(value.ToLowerInvariant());
						return op == "!="
							? $"(directoryitems.sha1 IS NULL OR LOWER(directoryitems.sha1) != {p})"
							: $"LOWER(directoryitems.sha1) = {p}";
					}

					case "infohash": {
						var p = AddParam(value.ToLowerInvariant());
						return op == "!="
							? $"(directoryitems.info_hash IS NULL OR LOWER(directoryitems.info_hash) != {p})"
							: $"LOWER(directoryitems.info_hash) = {p}";
					}
				}
			}

			return BuildNameLike(raw, negated: false);
		}

		private string BuildNameLike(string value, bool negated)
		{
			var escaped = EscapeLike(value);
			var p = AddParam($"%{escaped}%");
			return negated
				? $"directoryitems.name NOT LIKE {p} ESCAPE '\\'"
				: $"directoryitems.name LIKE {p} ESCAPE '\\'";
		}

		private string AddParam(object value)
		{
			var name = $"@p{_parameters.Count}";
			_parameters.Add((name, value));
			return name;
		}

		private static string EscapeLike(string value)
		{
			return value
				.Replace("\\", "\\\\")
				.Replace("%", "\\%")
				.Replace("_", "\\_");
		}

		private static bool TrySplitField(string raw, out string field, out string op, out string value)
		{
			field = string.Empty;
			op = "=";
			value = string.Empty;

			// Scan for operator delimiter (: !: >= <= != > < =) after a valid field identifier
			var opIdx = -1;
			var opLen = 0;
			for (var i = 0; i < raw.Length; i++) {
				var c = raw[i];
				if (char.IsLetterOrDigit(c)) {
					continue;
				}
				if (i == 0) {
					return false;
				}

				if (c == ':' || c == '=' || c == '>' || c == '<' || c == '!') {
					opIdx = i;
					if (i + 1 < raw.Length && (
						(c == '!' && (raw[i + 1] == ':' || raw[i + 1] == '=')) ||
						(c == '>' && raw[i + 1] == '=') ||
						(c == '<' && raw[i + 1] == '='))) {
						opLen = 2;
					} else if (c == '!') {
						return false;
					} else {
						opLen = 1;
					}
					break;
				}
				return false;
			}

			if (opIdx <= 0) {
				return false;
			}

			var candidateField = raw[..opIdx].ToLowerInvariant();
			if (candidateField is not ("name" or "filename" or "type" or "filetype" or "size" or "filesize" or "length" or "sha1" or "sha" or "infohash")) {
				return false;
			}

			var rawOp = raw.Substring(opIdx, opLen);
			var rest = raw[(opIdx + opLen)..];

			// Also allow syntax like size:>=100 or size:>100 or type:!=D
			if (rawOp == ":" && rest.Length > 1) {
				if (rest.StartsWith(">=", StringComparison.Ordinal) ||
					rest.StartsWith("<=", StringComparison.Ordinal) ||
					rest.StartsWith("!=", StringComparison.Ordinal)) {
					rawOp = rest[..2];
					rest = rest[2..];
				} else if (rest[0] == '>' || rest[0] == '<' || rest[0] == '=') {
					rawOp = rest[..1];
					rest = rest[1..];
				}
			}

			if (rest.Length == 0) {
				return false;
			}

			field = candidateField;
			op = rawOp is "!:" or "!=" ? "!=" : (rawOp == ":" ? "=" : rawOp);
			value = rest;
			return true;
		}

		private static bool TryParseSize(string text, out long bytes)
		{
			bytes = 0;
			var s = text.Trim();
			if (s.Length == 0) {
				return false;
			}

			long multiplier = 1;
			var lower = s.ToLowerInvariant();
			if (lower.EndsWith("tb", StringComparison.Ordinal)) {
				multiplier = 1024L * 1024 * 1024 * 1024;
				s = s[..^2];
			} else if (lower.EndsWith("gb", StringComparison.Ordinal)) {
				multiplier = 1024L * 1024 * 1024;
				s = s[..^2];
			} else if (lower.EndsWith("mb", StringComparison.Ordinal)) {
				multiplier = 1024L * 1024;
				s = s[..^2];
			} else if (lower.EndsWith("kb", StringComparison.Ordinal)) {
				multiplier = 1024L;
				s = s[..^2];
			} else if (lower.EndsWith('t')) {
				multiplier = 1024L * 1024 * 1024 * 1024;
				s = s[..^1];
			} else if (lower.EndsWith('g')) {
				multiplier = 1024L * 1024 * 1024;
				s = s[..^1];
			} else if (lower.EndsWith('m')) {
				multiplier = 1024L * 1024;
				s = s[..^1];
			} else if (lower.EndsWith('k')) {
				multiplier = 1024L;
				s = s[..^1];
			} else if (lower.EndsWith('b')) {
				s = s[..^1];
			}

			if (double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
				num >= 0 && !double.IsNaN(num) && !double.IsInfinity(num)) {
				var scaled = num * multiplier;
				if (scaled <= long.MaxValue) {
					bytes = (long)scaled;
					return true;
				}
			}

			return false;
		}
	}
}
