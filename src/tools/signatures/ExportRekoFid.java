// Export unambiguous Function ID matches from an analyzed program as PAT records.
// Headless arguments are the new output path followed by one or more .fidb paths.
//@category FunctionID

import ghidra.app.script.GhidraScript;
import ghidra.feature.fid.db.*;
import ghidra.feature.fid.service.*;
import java.io.*;
import java.nio.file.*;
import java.util.*;

public class ExportRekoFid extends GhidraScript {
    @Override
    protected void run() throws Exception {
        String[] args = getScriptArgs();
        if (args.length == 1) throw new IllegalArgumentException("Expected output.pat and a .fidb");
        Path output = args.length == 0 ? askFile("New PAT file", "Save").toPath() : Path.of(args[0]);
        Set<String> paths = new HashSet<>();
        if (args.length == 0) paths.add(askFile("Function ID database", "Open").getCanonicalPath());
        for (int i = 1; i < args.length; i++) paths.add(new File(args[i]).getCanonicalPath());

        FidFileManager manager = FidFileManager.getInstance();
        List<FidFile> attached = new ArrayList<>();
        Set<String> records = new TreeSet<>();
        try {
            for (String path : paths) {
                var existing = manager.getFidFiles();
                FidFile db = manager.addUserFidFile(new File(path));
                if (db == null) throw new IOException("Invalid Function ID database " + path);
                if (!existing.contains(db)) attached.add(db);
                if (!db.isActive() || !db.canProcessLanguage(currentProgram.getLanguage()))
                    throw new IOException("Inactive or incompatible database " + path);
            }

            var service = new FidService();
            try (var query = service.openFidQueryService(currentProgram.getLanguage(), false)) {
                for (var result : service.processProgram(currentProgram, query,
                        service.getDefaultScoreThreshold(), monitor)) {
                    monitor.checkCancelled();
                    if (result.matches == null) continue;
                    Set<String> names = new HashSet<>();
                    for (var match : result.matches) {
                        var record = match.getFunctionRecord();
                        if (paths.contains(new File(record.getFidDb().getPath()).getCanonicalPath()))
                            names.add(record.getName());
                    }
                    if (names.size() != 1) continue;
                    String name = names.iterator().next();
                    if (!name.matches("[!-~]+")) continue;
                    var body = result.function.getBody();
                    long length = body.getNumAddresses();
                    if (length < 8 || length > 65535 || body.getNumAddressRanges() != 1 ||
                            !body.getMinAddress().equals(result.function.getEntryPoint())) continue;
                    byte[] data = getBytes(body.getMinAddress(), (int)length);
                    // Ghidra and Reko can load the same MZ or PE at different bases.
                    BitSet relocated = new BitSet(data.length);
                    var relocations = currentProgram.getRelocationTable().getRelocations(body);
                    while (relocations.hasNext()) {
                        var relocation = relocations.next();
                        int start = (int)relocation.getAddress().subtract(body.getMinAddress());
                        int size = relocation.getLength();
                        if (size > 0 && size <= data.length - start)
                            relocated.set(start, start + size);
                    }
                    if (data.length - relocated.cardinality() < 8) continue;
                    var buffer = new StringBuilder(data.length * 2);
                    var format = HexFormat.of().withUpperCase();
                    for (int i = 0; i < data.length; i++)
                        buffer.append(relocated.get(i) ? ".." : format.toHexDigits(data[i]));
                    String hex = buffer.toString();
                    String prefix = (hex + ".".repeat(64)).substring(0, 64);
                    String tail = hex.length() > 64 ? " " + hex.substring(64) : "";
                    records.add(String.format("%s 00 0000 %04X :0000 %s%s", prefix, length, name, tail));
                }
            }
        } finally {
            for (var db : attached) manager.removeUserFile(db);
        }
        try (var writer = Files.newBufferedWriter(output, StandardOpenOption.CREATE_NEW)) {
            for (String line : records) {
                writer.write(line);
                writer.newLine();
            }
            writer.write("---\n");
        }
        println("Exported " + records.size() + " Function ID matches to " + output);
    }
}
