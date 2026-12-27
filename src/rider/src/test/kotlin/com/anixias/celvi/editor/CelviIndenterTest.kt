package com.anixias.celvi.editor

import com.anixias.celvi.caseFiles
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertTrue

class CelviIndenterTest {
	private fun indentAfter(before: String, rest: String = "") =
		CelviIndenter.indentAt(before + rest, before.length, "\t")
	
	@Test
	fun indentsAfterExpressionArrows() {
		assertEquals("\t", indentAfter("describe: fun(enemy: imm[Enemy]) -> str =>\n"))
		assertEquals("\t\t\t", indentAfter("main: fun\n{\n\tmatch slot\n\t{\n\t\tfull(val texture) =>\n"))
	}
	
	@Test
	fun snapsBlocksBackToTheirHeader() {
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tmatch slot\n\t{\n\t\tfull(val texture) =>\n", "{"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tif health <= 0\n", "{"))
	}
	
	@Test
	fun indentsWrappedLinesOnce() {
		val start = "main: fun\n{\n\tval total = base +\n"
		assertEquals("\t\t", indentAfter(start))
		assertEquals("\t\t", indentAfter("$start\t\tbonus * multiplier +\n"))
		assertEquals("\t", indentAfter("$start\t\tbonus * multiplier +\n\t\textra\n"))
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tprint(first,\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tprint(first,\n\t\tsecond)\n"))
	}
	
	@Test
	fun indentsBracelessBodies() {
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tif health <= 0\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tif health <= 0\n\t\tret\n"))
		assertEquals("\t\t\t", indentAfter("main: fun\n{\n\tfor x in xs\n\t\tif x > 0\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tfor x in xs\n\t\tif x > 0\n\t\t\tshow(x)\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tif a\n\t{\n\t\tshow(a)\n\t}\n"))
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tif a\n\t\tshow(a)\n\telse\n"))
		assertEquals("\t\t", indentAfter("main: fun\n{\n\touter: while running\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tdo\n\t\tstep()\n\twhile running\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tmatch slot\n"))
	}
	
	@Test
	fun endsStatementsThatShareTheirKeywordsLine() {
		assertEquals("\t", indentAfter("main: fun\n{\n\tdefer close(a)\n"))
		assertEquals("\t", indentAfter("main: fun\n{\n\tif a\n\t\tshow(a)\n\telse hide(a)\n"))
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tdefer\n"))
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tdefer if a\n"))
		assertEquals("\t\t", indentAfter("main: fun\n{\n\tif a\n\t\tshow(a)\n\telse if b\n"))
	}
	
	@Test
	fun leavesLoopsAfterTheirIf() {
		val loop = "main: fun\n{\n\tfor a in list\n\t\tif a\n\t\t\tshow(a)\n\t\telse\n\t\t\thide(a)\n"
		assertEquals("\t", indentAfter(loop))
	}
	
	@Test
	fun alignsElseWithTheIfThatHasNone() {
		val ifs = "main: fun\n{\n\tif a\n\t\tif b\n\t\t\tshow(a)\n"
		assertEquals("\t\t", indentAfter(ifs, "else"))
		assertEquals("\t", indentAfter("$ifs\t\telse\n\t\t\thide(a)\n", "else"))
	}
	
	@Test
	fun indentsGeneratedDeclarations() {
		val loop = "for T in modOf(shapes).types\n\tT: impl Shows\n"
		assertEquals("\t", indentAfter(loop, "{"))
		assertEquals("", indentAfter("$loop\t{\n\t}\n"))
	}
	
	@Test
	fun indentsRequirementLists() {
		val header = "Sorts: trait req\n"
		assertEquals("\t", indentAfter(header))
		assertEquals("", indentAfter("$header\tif a\n\t\tRanks\n", "{"))
	}
	
	@Test
	fun alignsClosingBrackets() {
		assertEquals("\t", indentAfter("main: fun\n{\n\tif a\n\t{\n\t\tshow(a)\n", "}"))
		assertEquals("", indentAfter("main: fun\n{\n\tshow(a)\n", "}"))
	}
	
	@Test
	fun agreesWithTheTestCases() {
		val mismatches = mutableListOf<String>()
		var lines = 0
		for (file in caseFiles("run")) {
			val text = file.readText().replace("\r\n", "\n")
			var lineStart = 0
			for (line in text.split('\n')) {
				val content = line.trimStart(' ', '\t')
				if (content.isNotEmpty()) {
					lines++
					val expected = line.substring(0, line.length - content.length)
					val actual = CelviIndenter.indentAt(text, lineStart, "\t")
					if (actual != null && actual != expected)
						mismatches += "$file:${text.substring(0, lineStart).count { it == '\n' } + 1}: " +
							"expected ${expected.length}, got ${actual.length}: $content"
				}
				
				lineStart += line.length + 1
			}
		}
		
		assertTrue(mismatches.isEmpty(), "${mismatches.size} of $lines lines:\n" + mismatches.take(60).joinToString("\n"))
	}
}
