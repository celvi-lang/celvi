package com.anixias.celvi

import java.io.File
import kotlin.test.assertTrue

// Cases are in <feature>/run and <feature>/errors
fun caseFiles(kind: String): List<File> {
	val features = File(System.getProperty("celvi.cases")).listFiles().orEmpty().sorted()
	val files = features.flatMap { sourcesIn(it.resolve(kind)) }
	assertTrue(files.isNotEmpty(), "No .ce files in the $kind folders")
	
	return files
}

private fun sourcesIn(directory: File) = directory.walkTopDown().filter { it.extension == "ce" }.toList()
