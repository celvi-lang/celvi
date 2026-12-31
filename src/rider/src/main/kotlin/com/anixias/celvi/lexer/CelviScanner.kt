package com.anixias.celvi.lexer

class CelviScanner {
	companion object {
		const val NORMAL = 0
		const val STRING_CONTENT = 1
		const val SUFFIX = 2
		const val FORMAT = 3
		const val HOLE = 100
		const val CHAR_CONTENT = 1000
		const val NESTED_STRING_CONTENT = 2000
		
		private val keywords = buildMap {
			for (word in listOf("fun", "rec", "enum", "union", "trait", "impl", "mod", "use", "ext", "op", "prop", "get", "set"))
				put(word, CelviToken.DECLARATION_KEYWORD)
			for (word in listOf("if", "else", "for", "in", "loop", "while", "do", "break", "cont", "ret", "match", "is", "when", "panic", "defer"))
				put(word, CelviToken.CONTROL_KEYWORD)
			for (word in listOf("val", "var", "const", "mut", "own", "pub", "pvt", "req", "weak", "dyn", "atomic", "copy", "relaxed", "acquire", "release"))
				put(word, CelviToken.MODIFIER_KEYWORD)
			for (word in listOf("true", "false", "null", "undef", "default", "self"))
				put(word, CelviToken.VALUE_KEYWORD)
			for (word in listOf("new", "drop", "sizeOf", "alignOf", "nameOf", "typeOf", "modOf", "as"))
				put(word, CelviToken.OPERATOR_KEYWORD)
		}
		
		private fun isIdentifierStart(codePoint: Int) = codePoint == '_'.code ||
			when (Character.getType(codePoint).toByte()) {
				Character.UPPERCASE_LETTER, Character.LOWERCASE_LETTER, Character.TITLECASE_LETTER,
				Character.MODIFIER_LETTER, Character.OTHER_LETTER, Character.LETTER_NUMBER -> true
				
				else -> false
			}
		
		fun isIdentifierContinue(codePoint: Int) = isIdentifierStart(codePoint) ||
			when (Character.getType(codePoint).toByte()) {
				Character.NON_SPACING_MARK, Character.COMBINING_SPACING_MARK, Character.DECIMAL_DIGIT_NUMBER,
				Character.CONNECTOR_PUNCTUATION -> true
				
				else -> false
			}
		
		val reservedWords = setOf(
			"alignOf", "atomic", "break", "const", "cont", "default", "defer", "do", "drop", "dyn", "else", "false", "for",
			"fun", "if", "in", "is", "loop", "match", "modOf", "mut", "nameOf", "new", "null", "own", "panic",
			"ret", "self", "sizeOf", "true", "typeOf", "undef", "use", "val", "var", "when", "while"
		)
		
		private val builtinTypes = setOf(
			"i8", "i16", "i32", "i64", "i128", "isize", "u8", "u16", "u32", "u64", "u128", "usize", "f32", "f64",
			"char", "bool", "str", "cstr", "fstr", "ptr", "imm", "array", "never", "Self"
		)
		
		private val operators = setOf(
			"!", "!=", "#", "%", "%=", "&", "&&", "&=", "(", ")", "*", "*%", "*%=", "*=", "+", "+%", "+%=", "+=", ",",
			"-", "-%", "-%=", "-=", "->", ".", "..", "...", "..=", "/", "/=", ":", "<", "<<", "<<<", "<<<=", "<<=",
			"<=", "=", "==", "=>", ">", ">=", ">>", ">>=", ">>>", ">>>=", "?", "@", "[", "]", "^", "^=", "{", "|",
			"|=", "||", "}", "~"
		)
		
		private const val LONGEST_OPERATOR = 4
		private const val NO_QUOTE = -1
		
		private val valueEnds = setOf(
			CelviToken.IDENTIFIER, CelviToken.BUILTIN_TYPE, CelviToken.VALUE_KEYWORD, CelviToken.INTEGER,
			CelviToken.FLOAT, CelviToken.LITERAL_SUFFIX, CelviToken.STRING, CelviToken.CHAR, CelviToken.RIGHT_PAREN,
			CelviToken.RIGHT_BRACKET, CelviToken.RIGHT_BRACE
		)
		
		fun isKeyword(text: String) = text in reservedWords
		
		fun keywordCategory(text: String) = keywords[text]
		
		fun isBuiltinType(text: String) = text in builtinTypes
	}
	
	private var buffer: CharSequence = ""
	private var bufferEnd = 0
	private var state = NORMAL
	private var closingQuote = NO_QUOTE
	
	var tokenStart = 0
		private set
	var tokenEnd = 0
		private set
	var tokenType: CelviToken? = null
		private set
	var tokenState = NORMAL
		private set
	
	fun start(buffer: CharSequence, start: Int, end: Int, initialState: Int) {
		val startsInHole = initialState == FORMAT || initialState >= HOLE
		startAt(buffer, start, end, initialState, if (startsInHole) findClosingQuote(buffer, start, end) else NO_QUOTE)
	}
	
	private fun startAt(buffer: CharSequence, start: Int, end: Int, initialState: Int, quote: Int) {
		this.buffer = buffer
		bufferEnd = end
		state = initialState
		closingQuote = quote
		tokenEnd = start
		advance()
	}
	
	private fun findClosingQuote(buffer: CharSequence, position: Int, end: Int): Int {
		var lineStart = position
		while (lineStart > 0 && !isNewline(buffer[lineStart - 1]))
			lineStart--
		
		val scanner = CelviScanner()
		scanner.start(buffer, lineStart, end, NORMAL)
		while (scanner.tokenType != null && scanner.tokenStart < position)
			scanner.advance()
		
		return scanner.closingQuote
	}
	
	fun advance() {
		tokenStart = tokenEnd
		tokenState = state
		if (tokenStart >= bufferEnd) {
			tokenType = null
			return
		}
		
		if (state == FORMAT) {
			state = HOLE
			tokenEnd = tokenStart
			var escaped = false
			val limit = if (closingQuote >= tokenStart) closingQuote else bufferEnd
			while (tokenEnd < limit && !isNewline(buffer[tokenEnd]) && (buffer[tokenEnd] != '}' || escaped)) {
				escaped = buffer[tokenEnd] == '\\' && !escaped
				tokenEnd++
			}
			
			if (tokenEnd > tokenStart) {
				tokenType = CelviToken.FORMAT_SPEC
				return
			}
		}
		
		if (state == SUFFIX) {
			state = NORMAL
			tokenEnd = tokenStart
			while (tokenEnd < bufferEnd && (buffer[tokenEnd].isLetterOrDigit() || buffer[tokenEnd] == '_'))
				tokenEnd++
			
			if (tokenEnd > tokenStart) {
				tokenType = CelviToken.LITERAL_SUFFIX
				return
			}
		}
		
		tokenType = when {
			isNewline(buffer[tokenStart]) -> scanCode()
			tokenStart == closingQuote -> scanStringRun()
			state >= CHAR_CONTENT -> scanQuotedContent()
			state == STRING_CONTENT -> scanStringContent()
			else -> scanCode()
		}
	}
	
	private val inHole get() = state >= HOLE
	
	private fun scanCode(): CelviToken {
		val c = buffer[tokenStart]
		if (c.isWhitespace())
			return scanWhitespace()
		
		if (c in '0'..'9')
			return finish(scanNumber())
		
		val codePoint = Character.codePointAt(buffer, tokenStart)
		if (isIdentifierStart(codePoint))
			return scanIdentifier()
		
		if (c == '"') {
			if (!inHole)
				return scanStringStart()
			
			tokenEnd = tokenStart + 1
			return scanQuotedRun(NESTED_STRING_CONTENT, state)
		}
		
		if (c == '\'') {
			tokenEnd = tokenStart + 1
			return scanQuotedRun(CHAR_CONTENT, state)
		}
		
		if (c == '/' && tokenStart + 1 < bufferEnd && buffer[tokenStart + 1] == '/') {
			tokenEnd = tokenStart + 2
			while (tokenEnd < bufferEnd && !isNewline(buffer[tokenEnd]))
				tokenEnd++
			
			val isDocumentation = tokenEnd >= tokenStart + 3 && buffer[tokenStart + 2] == '/' &&
				(tokenEnd == tokenStart + 3 || buffer[tokenStart + 3] != '/')
			
			return if (isDocumentation) CelviToken.DOC_COMMENT else CelviToken.LINE_COMMENT
		}
		
		if (c == '/' && tokenStart + 1 < bufferEnd && buffer[tokenStart + 1] == '*')
			return scanBlockComment()
		
		if (inHole)
			scanHoleSymbol(c)?.let { return it }
		
		val operator = scanOperator()
		if (operator != null)
			return operator
		
		tokenEnd = tokenStart + Character.charCount(codePoint)
		return finish(CelviToken.BAD_CHARACTER)
	}
	
	private fun finish(type: CelviToken): CelviToken {
		if (!inHole && state != SUFFIX)
			state = NORMAL
		
		return type
	}
	
	private fun scanWhitespace(): CelviToken {
		tokenEnd = tokenStart
		var sawNewline = false
		while (tokenEnd < bufferEnd && buffer[tokenEnd].isWhitespace()) {
			sawNewline = sawNewline || isNewline(buffer[tokenEnd])
			tokenEnd++
		}
		
		if (sawNewline)
			state = NORMAL
		
		return CelviToken.WHITESPACE
	}
	
	private fun scanBlockComment(): CelviToken {
		var depth = 1
		tokenEnd = tokenStart + 2
		while (tokenEnd < bufferEnd && depth > 0) {
			val pair = if (tokenEnd + 1 < bufferEnd) "${buffer[tokenEnd]}${buffer[tokenEnd + 1]}" else ""
			when (pair) {
				"/*" -> {
					depth++
					tokenEnd += 2
				}
				
				"*/" -> {
					depth--
					tokenEnd += 2
				}
				
				else -> tokenEnd++
			}
		}
		
		return CelviToken.BLOCK_COMMENT
	}
	
	private fun scanIdentifier(): CelviToken {
		tokenEnd = tokenStart + Character.charCount(Character.codePointAt(buffer, tokenStart))
		while (tokenEnd < bufferEnd) {
			val codePoint = Character.codePointAt(buffer, tokenEnd)
			if (!isIdentifierContinue(codePoint))
				break
			
			tokenEnd += Character.charCount(codePoint)
		}
		
		val text = buffer.subSequence(tokenStart, tokenEnd).toString()
		return finish(when (text) {
			in reservedWords -> keywords.getValue(text)
			in builtinTypes -> CelviToken.BUILTIN_TYPE
			else -> CelviToken.IDENTIFIER
		})
	}
	
	private fun scanNumber(): CelviToken {
		if (buffer[tokenStart] == '0' && tokenStart + 1 < bufferEnd && buffer[tokenStart + 1] in "xXbBoO") {
			val radix = when (buffer[tokenStart + 1]) {
				'x', 'X' -> 16
				'o', 'O' -> 8
				else -> 2
			}
			
			var end = tokenStart + 2
			while (end < bufferEnd && (buffer[end].isLetterOrDigit() || buffer[end] == '_'))
				end++
			
			var digitsEnd = tokenStart + 2
			while (digitsEnd < end && !(buffer[digitsEnd].isLetter() && !isRadixDigit(buffer[digitsEnd], radix)))
				digitsEnd++
			
			tokenEnd = digitsEnd
			if (end > digitsEnd && !inHole)
				state = SUFFIX
			
			return CelviToken.INTEGER
		}
		
		var end = skipDigits(tokenStart + 1)
		var type = CelviToken.INTEGER
		if (end + 1 < bufferEnd && buffer[end] == '.' && buffer[end + 1] in '0'..'9') {
			end = skipDigits(end + 1)
			type = CelviToken.FLOAT
		}
		
		if (end < bufferEnd && buffer[end] in "eE") {
			var exponent = end + 1
			if (exponent < bufferEnd && buffer[exponent] in "+-")
				exponent++
			
			if (exponent < bufferEnd && buffer[exponent] in '0'..'9') {
				end = skipDigits(exponent)
				type = CelviToken.FLOAT
			}
		}
		
		tokenEnd = end
		markSuffix(end)
		return type
	}
	
	private fun markSuffix(position: Int) {
		if (position < bufferEnd && buffer[position].isLetter() && !inHole)
			state = SUFFIX
	}
	
	private fun skipDigits(position: Int): Int {
		var end = position
		while (end < bufferEnd && (buffer[end] in '0'..'9' || buffer[end] == '_'))
			end++
		
		return end
	}
	
	private fun scanStringStart(): CelviToken {
		tokenEnd = tokenStart + 1
		return scanStringRun()
	}
	
	private fun scanStringContent(): CelviToken {
		val c = buffer[tokenStart]
		if (c == '\\')
			return scanEscape()
		
		if (c == '{') {
			tokenEnd = tokenStart + 1
			state = HOLE
			closingQuote = findHoleQuote(tokenEnd)
			return CelviToken.INTERPOLATION_START
		}
		
		tokenEnd = tokenStart
		return scanStringRun()
	}
	
	private fun findHoleQuote(start: Int): Int {
		val scanner = CelviScanner()
		scanner.startAt(buffer, start, bufferEnd, HOLE, NO_QUOTE)
		var candidate = NO_QUOTE
		var depth = 0
		var previous: CelviToken? = null
		while (scanner.tokenStart < bufferEnd && !isNewline(buffer[scanner.tokenStart])) {
			val position = scanner.tokenStart
			val type = scanner.tokenType
			if (type == CelviToken.INTERPOLATION_END)
				return NO_QUOTE
			
			if (type == CelviToken.FORMAT_SEPARATOR) {
				val quote = findSpecQuote(scanner.tokenEnd)
				return if (quote == NO_QUOTE || candidate == NO_QUOTE) quote else candidate
			}
			
			if (type == CelviToken.STRING) {
				val canClose = depth == 0 || previous in valueEnds
				if (candidate == NO_QUOTE && canClose)
					candidate = position
				
				if (!scanner.skipNestedString())
					return if (candidate == NO_QUOTE) position else candidate
			} else {
				depth = maxOf(depth + nestingOf(type), 0)
				scanner.advance()
			}
			
			if (type != CelviToken.WHITESPACE && type != CelviToken.BLOCK_COMMENT)
				previous = type
		}
		
		return NO_QUOTE
	}
	
	private fun nestingOf(type: CelviToken?) = when (type) {
		CelviToken.LEFT_PAREN, CelviToken.LEFT_BRACKET, CelviToken.LEFT_BRACE -> 1
		CelviToken.RIGHT_PAREN, CelviToken.RIGHT_BRACKET, CelviToken.RIGHT_BRACE -> -1
		else -> 0
	}
	
	private fun skipNestedString(): Boolean {
		val contentStart = tokenStart + 1
		var isClosed: Boolean
		do {
			isClosed = tokenType == CelviToken.STRING && tokenEnd > contentStart && buffer[tokenEnd - 1] == '"'
			advance()
		} while (tokenType != null && tokenState >= NESTED_STRING_CONTENT)
		
		return isClosed
	}
	
	private fun findSpecQuote(start: Int): Int {
		var quote = NO_QUOTE
		var escaped = false
		var position = start
		while (position < bufferEnd && !isNewline(buffer[position])) {
			val c = buffer[position]
			when {
				escaped -> escaped = false
				c == '\\' -> escaped = true
				c == '}' -> return NO_QUOTE
				c == '"' && quote == NO_QUOTE -> quote = position
			}
			
			position++
		}
		
		return quote
	}
	
	private fun scanStringRun(): CelviToken {
		while (tokenEnd < bufferEnd) {
			when (buffer[tokenEnd]) {
				'"' -> {
					tokenEnd++
					state = NORMAL
					markSuffix(tokenEnd)
					return CelviToken.STRING
				}
				
				'\\', '{' -> {
					state = STRING_CONTENT
					return CelviToken.STRING
				}
				
				'\n', '\r' -> {
					state = NORMAL
					return CelviToken.STRING
				}
				
				else -> tokenEnd++
			}
		}
		
		state = NORMAL
		return CelviToken.STRING
	}
	
	private fun scanEscape(): CelviToken {
		val kind = if (tokenStart + 1 < bufferEnd) buffer[tokenStart + 1] else null
		val (length, isValid) = when (kind) {
			null, '\n', '\r' -> 1 to false
			'\\', '\'', '"', '0', 'a', 'b', 'f', 'n', 'r', 't', 'v', '{', '}' -> 2 to true
			'o' -> 5 to hasDigits(tokenStart + 2, 3) { it in '0'..'7' }
			'x' -> 4 to hasDigits(tokenStart + 2, 2) { isHexDigit(it) }
			'u' -> 6 to hasDigits(tokenStart + 2, 4) { isHexDigit(it) }
			'U' -> 10 to hasDigits(tokenStart + 2, 8) { isHexDigit(it) }
			else -> 2 to false
		}
		
		tokenEnd = tokenStart + if (isValid) length else minOf(length, 2)
		return if (isValid) CelviToken.STRING_ESCAPE else CelviToken.INVALID_STRING_ESCAPE
	}
	
	private fun hasDigits(position: Int, count: Int, isDigit: (Char) -> Boolean) =
		position + count <= bufferEnd && (0 until count).all { isDigit(buffer[position + it]) }
	
	private fun scanQuotedContent(): CelviToken {
		if (buffer[tokenStart] == '\\')
			return scanEscape()
		
		tokenEnd = tokenStart
		val content = if (state >= NESTED_STRING_CONTENT) NESTED_STRING_CONTENT else CHAR_CONTENT
		return scanQuotedRun(content, state - content)
	}
	
	private fun scanQuotedRun(content: Int, outerState: Int): CelviToken {
		val (quote, type) = if (content == CHAR_CONTENT) '\'' to CelviToken.CHAR else '"' to CelviToken.STRING
		state = outerState
		while (tokenEnd < bufferEnd && !isNewline(buffer[tokenEnd])) {
			val c = buffer[tokenEnd]
			if (c == '\\') {
				state = content + outerState
				return type
			}
			
			tokenEnd++
			if (c == quote) {
				markSuffix(tokenEnd)
				break
			}
		}
		
		return finish(type)
	}
	
	private fun scanHoleSymbol(c: Char): CelviToken? {
		val depth = state - HOLE
		return when {
			c == '{' -> {
				tokenEnd = tokenStart + 1
				state = HOLE + depth + 1
				CelviToken.LEFT_BRACE
			}
			
			c == '}' && depth == 0 -> {
				tokenEnd = tokenStart + 1
				state = STRING_CONTENT
				CelviToken.INTERPOLATION_END
			}
			
			c == '}' -> {
				tokenEnd = tokenStart + 1
				state = HOLE + depth - 1
				CelviToken.RIGHT_BRACE
			}
			
			c == ':' && depth == 0 -> {
				tokenEnd = tokenStart + 1
				state = FORMAT
				CelviToken.FORMAT_SEPARATOR
			}
			
			else -> null
		}
	}
	
	private fun scanOperator(): CelviToken? {
		var length = minOf(LONGEST_OPERATOR, bufferEnd - tokenStart)
		while (length > 0) {
			val text = buffer.subSequence(tokenStart, tokenStart + length).toString()
			if (text in operators) {
				tokenEnd = tokenStart + length
				return classifyOperator(text)
			}
			
			length--
		}
		
		return null
	}
	
	private fun classifyOperator(text: String): CelviToken {
		val type = when (text) {
			"{" -> CelviToken.LEFT_BRACE
			"}" -> CelviToken.RIGHT_BRACE
			"(" -> CelviToken.LEFT_PAREN
			")" -> CelviToken.RIGHT_PAREN
			"[" -> CelviToken.LEFT_BRACKET
			"]" -> CelviToken.RIGHT_BRACKET
			"," -> CelviToken.COMMA
			"." -> CelviToken.DOT
			":" -> CelviToken.COLON
			"->", "=>" -> CelviToken.ARROW
			else -> CelviToken.OPERATOR
		}
		
		return finish(type)
	}
	
	private fun isNewline(c: Char) = c == '\n' || c == '\r'
	
	private fun isHexDigit(c: Char) = c in '0'..'9' || c in 'a'..'f' || c in 'A'..'F'
	
	private fun isRadixDigit(c: Char, radix: Int) = when (radix) {
		16 -> isHexDigit(c)
		8 -> c in '0'..'7'
		else -> c == '0' || c == '1'
	}
	
}
