package com.anixias.celvi.projects

import java.io.File
import kotlin.io.path.createTempDirectory
import kotlin.test.AfterTest
import kotlin.test.Test
import kotlin.test.assertEquals

class CelviModulesTest {
	private val root = createTempDirectory("celvi-modules").toFile()
	private val project = File(root, "game.celp").apply { createNewFile() }

	@AfterTest
	fun deleteFiles() {
		root.deleteRecursively()
	}

	@Test
	fun addsFoldersToTheModuleBesideTheProject() {
		write("main.ce", "\uFEFFmod celvi\n")
		assertEquals("celvi", moduleFor("."))
		assertEquals("celvi.text", moduleFor("text"))
		assertEquals("celvi.text.unicode", moduleFor("text/unicode"))
	}

	@Test
	fun ignoresOtherModulesInTheFolder() {
		write("main.ce", "mod celvi\n")
		write("text/token.ce", "mod celvi\n")
		assertEquals("celvi.text", moduleFor("text"))
	}

	@Test
	fun findsTheModuleFromFilesInOtherFolders() {
		write("fs/file.ce", "/// Files.\nmod std.fs\n")
		assertEquals("std", moduleFor("."))
		assertEquals("std.time", moduleFor("time"))
	}

	@Test
	fun usesTheProjectNameWithoutFiles() {
		assertEquals("game", moduleFor("."))
		assertEquals("game.world", moduleFor("world"))
	}

	@Test
	fun ignoresNestedProjects() {
		write("tools/tools.celp", "")
		write("tools/main.ce", "mod other.tools\n")
		assertEquals("game.world", moduleFor("world"))
	}

	private fun moduleFor(folder: String) = CelviModules.moduleFor(project, File(root, folder).normalize())

	private fun write(path: String, text: String) = File(root, path).run {
		parentFile.mkdirs()
		writeText(text)
	}
}
