#!/usr/bin/env python3
"""Read-only source contracts and synthetic boundary checks. Run with python -I -B -S.

Reads only this checkout's sources; never imports the old runners or loads a binary.
These checks detect specific regressions, not actual I/O, recovery or Shell behavior.
A refactor may need a corresponding, independently reviewed contract update.
"""
from pathlib import Path
import re


def _code(text):
    # Do not let examples in comments stand in for the implementation. Preserve
    # quoted text (including verbatim C# paths) when locating comment boundaries.
    tokens = r'''@"(?:[^"]|"")*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|//[^\n]*|/\*.*?\*/'''
    return re.sub(tokens, lambda m: ' ' if m[0].startswith('/') else m[0], text, flags=re.S)


def _method(code, name):
    # Current C#/C++ style: opening and closing braces at declaration indent.
    # Missing/ambiguous definitions do not fall back to searching the whole file.
    pattern = (r'^(?P<indent>[ \t]*)[\w:<> ,\t]+\b' + re.escape(name)
               + r'\s*\([^;{}]*\)\s*\{.*?^(?P=indent)\}')
    found = list(re.finditer(pattern, code, re.M | re.S))
    return re.sub(r'\s+', '', found[0][0]) if len(found) == 1 else ''


def _ordered(body, *steps):
    pos = 0
    for step in steps:
        start = body.find(step, pos)
        if start < 0:
            return False
        pos = start + len(step)
    return True


def _growth(body, api, accepted, minimum):
    loop = re.search(r'DWORDcapacity=MAX_PATH;for\(intattempt=0;attempt<(\d+);attempt\+\+\)', body)
    if not loop or not _ordered(body[loop.end():], 'vector<wchar_t>buffer(capacity,', api,
                                accepted, 'if(capacity>0x10000)break;', 'capacity*=2;'):
        return False
    # Number of real attempts, not the unused doubling after the final call.
    return 260 << min(int(loop[1]) - 1, 8) >= minimum if int(loop[1]) > 0 else False


def native_capacity_checks(code):
    """B6: require all five sites independently, not a global count of *= 2."""
    module = _method(code, 'ModulePath')
    root = _method(code, 'IsRealFileOrFolder')
    exe = _method(code, 'ReadRegisteredExePath')
    language = _method(code, 'ReadLanguageFromRegistry')
    selected = _method(code, 'ReadSelectedPaths')
    yield 'module', _growth(module, 'GetModuleFileNameW(g_module,&buffer[0],capacity)',
                            'if(length<capacity)returnstd::wstring(&buffer[0],length);', 32768)
    # This loop reaches 2080 slots, not 2080 characters: length + 1 must be strictly smaller.
    yield 'volume-root', _growth(root, 'GetVolumePathNameW(path,&buffer[0],capacity)',
                                 'if(length+1<capacity)', 2080)
    yield 'registered-exe', _ordered(exe,
        'RegQueryValueExW(key.value,L"MainExePath",nullptr,&type,nullptr,&size)',
        'size%sizeof(wchar_t)', 'vector<wchar_t>buffer(size/sizeof(wchar_t)+1,',
        'buffer.size()*sizeof(wchar_t)', 'RegQueryValueExW(key.value,L"MainExePath",',
        'reinterpret_cast<BYTE*>(&buffer[0]),&bufferBytes)', 'buffer.back()=', 'path.assign(&buffer[0])')
    yield 'language', _ordered(language,
        'maxBytes=1024*1024;', 'for(intattempt=0;attempt<4;++attempt)',
        'RegQueryValueExW(key.value,L"Language",nullptr,&type,nullptr,&bytes)',
        'bytes>maxBytes||bytes%sizeof(wchar_t)!=0', 'vector<wchar_t>buffer(bytes/sizeof(wchar_t)+1)',
        'DWORDsize=bytes;', 'RegQueryValueExW(key.value,L"Language",',
        'reinterpret_cast<BYTE*>(buffer.data()),&size)', 'if(result==ERROR_MORE_DATA)continue;',
        'result!=ERROR_SUCCESS||type!=REG_SZ', 'size>bytes||size%sizeof(wchar_t)!=0',
        'length=size/sizeof(wchar_t);', 'buffer[length]=', 'wmemchr(buffer.data(),',
        'returnstd::wstring(buffer.data(),length);')
    capacities = re.search(r'for\(DWORDcapacity:\{static_cast<DWORD>\(MAX_PATH\),(\d+)UL\}\)', selected)
    yield 'cida', bool(capacities and _ordered(selected,
        'CF_HDROP', 'DragQueryFileW(drop,i,nullptr,0)', 'DragQueryFileW(drop,i,&buffer[0],length+1)',
        'if(!paths.empty())returntrue;', capacities[0],
        'if(pathBuffer.size()<capacity)pathBuffer.resize(capacity);',
        'if(!SHGetPathFromIDListEx(full,pathBuffer.data(),capacity,GPFIDL_DEFAULT)',
        '&&!(capacity==MAX_PATH&&SHGetPathFromIDListW(full,pathBuffer.data())))continue;',
        'length=wcsnlen_s(pathBuffer.data(),capacity);', 'if(length>0&&length<capacity)',
        'paths.emplace_back(pathBuffer.data(),length);break;'))
    # Buffer arithmetic only. 1 unit for the terminator, no promise that a PIDL resolves.
    slots = (260, int(capacities[1])) if capacities else ()
    boundaries = {0: None, 259: 260, 260: 32768, 2079: 32768, 2080: 32768,
                  32767: 32768, 32768: None}
    yield 'cida-synthetic', all(next((n for n in slots if 0 < length < n), None) == expected
                                for length, expected in boundaries.items())


def path_probe_ok(returncode, stdout, path):
    """The .NET probe prints Boolean.TrueString and UTF-16 code-unit lengths."""
    size = len(path.encode('utf-16-le')) // 2
    return returncode == 0 and stdout.splitlines() == [
        'LOADED', 'PATH_OK=True', f'GOT_LEN={size} EXPECT_LEN={size}']


def _registration_source(code):
    # _code has removed comments. A string example cannot supply a missing guard.
    literals = r'''@"(?:[^"]|"")*"|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*' '''
    return re.sub(literals, lambda m: m[0] if m[0] == '"Extract"' else '""', code, flags=re.S | re.X)


def registration_delegates(state):
    # Check complete forwarding bodies, not just the presence of a protected but unused Core.
    state = _registration_source(_code(state))
    return (_method(state, 'TryMarkTaskStartedWithFormat') ==
            'publicstaticboolTryMarkTaskStartedWithFormat(stringoutputDirectory,stringarchiveFormat,stringoperation)'
            '{returnTryRegisterTask(outputDirectory,archiveFormat,operation,null);}' and
            _method(state, 'TryRegisterTask') ==
            'internalstaticboolTryRegisterTask(stringoutputDirectory,stringarchiveFormat,stringoperation,stringarchiveName)'
            '{returnTryRegisterTaskCore(outputDirectory,archiveFormat,operation,archiveName,false);}' and
            _method(state, 'TryRegisterExtraction') ==
            'internalstaticboolTryRegisterExtraction(stringoutputDirectory,stringarchiveFormat)'
            '{returnTryRegisterTaskCore(outputDirectory,archiveFormat,"Extract",null,true);}')


def _registration_lock(state):
    lock = _method(state, 'TryCreateLock')
    # Leave the exclusive stream open for rollback on the same handle, never reopen by path.
    lock = re.sub(r',[1-9]\d*,(?=FileOptions\.None\)|true\))', ',size,', lock)
    write = ('stringpath=LockFilePath;if(!FileSystemHelper.IsWithinFilesystemBoundary(path,AppPaths.DataDirectory))returnfalse;'
             'using(varfs=newFileStream(path,FileMode.CreateNew,FileSystemRights.Write|FileSystemRights.Delete,'
             'FileShare.None,size,FileOptions.None)){SafeFileHandlehandle=fs.SafeFileHandle;try{'
             'using(varwriter=newStreamWriter(fs,_utf8NoBom,size,true)){foreach(stringlineinlines)writer.WriteLine(line);'
             'writer.Flush();}fs.Flush(true);}')
    rollback = ('catch{byteremove=1;if(!SetFileInformationByHandle(handle,FileSystemHelper.FileDispositionInfo,refremove,1))'
                'LogService_Write("",LogService.ErrorLevel.Warning);throw;}}')
    return (lock.count('newFileStream(') == lock.count('SetFileInformationByHandle(') == lock.count('returntrue;') == 1
            and 'File.Delete(' not in lock and '#if' not in lock
            and write + rollback + 'owner=newJobLockSnapshot(lines);returntrue;' in lock)


def _registration_order(state, seven):
    if not registration_delegates(state):
        return False
    state = _registration_source(state)
    task = _method(state, 'TryRegisterTaskCore')
    extract = _method(_registration_source(seven), 'TryPrepareExtractOutputForTask')
    # A path precheck alone cannot reserve the directory. Require exclusive leaf creation,
    # pinning and the empty-directory check before the only active publication.
    exclusive = ('if(newExtraction){using(DataFileGuard.PinExistingDirectory('
                 'FileSystemHelper.GetDirectoryNameLongPathSafe(outputDirectory))){'
                 'if(!CreateDirectoryW(outputDirectory,IntPtr.Zero))thrownewIOException("");'
                 'extractionPin=DataFileGuard.PinExistingDirectory(outputDirectory);}'
                 'if(Directory.GetFileSystemEntries(outputDirectory).Length!=0)thrownewIOException("");}')
    # Normalize only the warning call, so a later unrelated return cannot satisfy a failure branch.
    task = re.sub(r'LogService_Write\([^;{}]*,LogService\.ErrorLevel\.Warning\);', '', task)
    return (_ordered(extract, 'if(!TaskStateService.TryRegisterExtraction(safeFolder,archiveFormat)){',
                     'returnfalse;}destinationDirectory=safeFolder;returntrue;}')
            and all(task.count(call) == 1 for call in ('MigrationGate.TryEnterWrite(', 'TryCreateLock(', 'CreateDirectoryW(', 'WriteState(',
                                                       'WriteOwnerMarker(', 'MigrationGate.ExitWrite(', 'returntrue;'))
            and '#if' not in task and task.count('newExtraction') == 5 and _registration_lock(state) and _ordered(task,
        'if(!MigrationGate.TryEnterWrite()){returnfalse;}', 'try{using(varmutex=AcquireMutex()){if(mutex==null){returnfalse;}',
        'if(!StatePathsSafe(root)||!FileSystemHelper.IsWithinFilesystemBoundary(LockFilePath,root)'
        '||!FileSystemHelper.IsWithinFilesystemBoundary(OwnerMarkerPath(outputDirectory),outputDirectory)){'
        'returnfalse;}if(newExtraction&&!ConfirmedMissing(outputDirectory))returnfalse;',
        'RecoverUnderLock();if(!TryCreateLock(outJobLockSnapshotowner)){returnfalse;}',
        exclusive + 'registering.ActivePublished=WriteState(StateActive,jobId,outputDirectory,owner.JobStartedAt,'
        'archiveFormat,operation);if(!registering.ActivePublished||!MatchesActiveState(registering)){',
        'returnfalse;}if(!WriteOwnerMarker(outputDirectory,jobId,archiveName)){',
        'if(TryCommitPendingFinish(registering)&&!newExtraction)TryDeleteEmptyGeneratedDirectory(outputDirectory);',
        'returnfalse;}if(!HasOwnerMarker(outputDirectory,jobId)){', 'returnfalse;}}', 'returntrue;}',
        'if(TryCommitPendingFinish(registering)&&registering.ActivePublished&&!newExtraction)'
        'TryDeleteEmptyGeneratedDirectory(outputDirectory);',
        'finally{extractionPin?.Dispose();MigrationGate.ExitWrite();}}'))


def _managed(state, mover, seven):
    scope = _method(state, 'SelectCleanupScope')
    ordinary = _method(state, 'CleanupFailedCompression')
    crash = _method(state, 'CleanupConfirmedResidue')
    core = _method(state, 'DeleteOutputDirectoryCore')
    yield 'C09-01 marker gate', _ordered(scope,
        'if(markerMatches)returnCleanupScope.OwnedDirectory;',
        'returnorigin==CleanupOrigin.Crash&&!markerExists?CleanupScope.TopLevel:CleanupScope.Keep;') and _ordered(
        core, 'SelectCleanupScope(origin,markerExists,HasOwnerMarker(trimmed,jobId))',
        'if(scope==CleanupScope.Keep)', 'returnCleanupDisposition.RetainedSafely;',
        'CleanupOrphanFilesOnly(trimmed);', 'DeleteOwnedDirectoryContents(trimmed,jobId);')
    yield 'DL-11 ordinary verdict', _ordered(ordinary,
        'if(!OwnsFailedCompression(job,directory))return;', 'JudgeProductSet(',
        'if(verdict==ProductSetVerdict.Complete)', 'return;}',
        'if(verdict==ProductSetVerdict.Unknown||!OwnsFailedCompression(job,directory))', 'return;}',
        'DeleteOutputDirectoryCore(directory,job.Owner.JobId,CleanupOrigin.Ordinary)')
    yield 'DL-12 crash verdict', _ordered(crash,
        'if(verdict==ProductSetVerdict.Incomplete&&HasArchiveCandidate(outputDir))', 'JudgeProductSet(',
        'if(verdict==ProductSetVerdict.Complete)', 'return;}',
        'if(verdict==ProductSetVerdict.Unknown)', 'return;}', 'DeleteOutputDirectory(outputDir,jobId)') and (
        'DeleteOutputDirectoryCore(outputDirectory,jobId,CleanupOrigin.Crash)' in _method(state, 'DeleteOutputDirectory'))
    orphan = _method(_registration_source(state), 'CleanupOrphanFilesOnly')
    yield 'DL-13 top-level only', orphan.count('File.Delete(') == 1 and _ordered(orphan,
        'files=Directory.GetFiles(directory);',
        'foreach(stringfileinfiles){stringname=Path.GetFileName(file);'
        'if(!IsIncompleteWriteArtifact(name)&&!IsSplitArchiveVolumeArtifact(name))continue;matched++;'
        'if(!FileSystemHelper.IsWithinFilesystemBoundary(file,directory)'
        '||FileSystemHelper.ExistsAsReparsePoint(file)){skipped++;continue;}try{File.Delete(file);') and _ordered(
        _method(state, 'HasVolumeSuffix'), 'if(number.Length!=3)returnfalse;', "if(c<'0'||c>'9')returnfalse;")
    yield 'C09-02 temp identity', _ordered(_method(state, 'CheckStateTemp'),
        'info.Links!=1||info.Volume==0||(info.IndexHigh|info.IndexLow)==0',
        'original.HasValue', 'info.Volume!=original.Value.Volume', 'info.IndexHigh!=original.Value.IndexHigh',
        'info.IndexLow!=original.Value.IndexLow', 'GetFinalPathNameByHandleW(') and _ordered(
        _method(state, 'WriteStateAtomic'), 'DataFileGuard.PinDirectory(', 'OpenStateTemp(',
        'CheckStateTemp(identity,tmp,allowedRoot)', 'CreateFileW(tmp,genericWrite,0,',
        'CheckStateTemp(handle,tmp,allowedRoot,original);', 'newFileStream(handle,FileAccess.Write)',
        'fs.SetLength(0);', 'fs.Write(', 'CheckStateTemp(current,tmp,allowedRoot,original);', 'File.Replace(')
    yield 'C09-03 registration order', _registration_order(state, seven)
    delete = _method(mover, 'DeleteSourceTree')
    yield 'C10-01 fail fast', _ordered(delete,
        'if(!copied.Files.TryGetValue(file,outreceipt)||!IsSafeToRemoveSourceFile(file,targetFile)',
        '||!DeleteOnlyIfSameFileObject(file,targetFile,receipt))thrownewIOException(',
        'copied.Removed.Add(file);', 'foreach(stringchildinDirectory.GetDirectories(currentDirectory))',
        'if(IsRecoveryDirectory(child)||ExistsAsReparsePoint(child))thrownewIOException(',
        'DeleteSourceTree(child,sourceRoot,targetRoot,copied);') and 'continue;' not in delete
    verify = 'RequireCopiedDirectory(currentDirectory,targetCurrent,copied);'
    yield 'C10-04 directory receipt', _ordered(_method(mover, 'RequireCopiedDirectory'),
        '!copied.Directories.TryGetValue(', '!receipt.Target.SameAs(destination)',
        '!receipt.Source.SameAs(original))thrownewIOException(') and _ordered(delete,
        verify, 'Directory.GetFiles(currentDirectory)', 'Directory.EnumerateFileSystemEntries(currentDirectory)',
        verify, 'if(!isRoot)Directory.Delete(currentDirectory,false);')


def checks():
    root = Path(__file__).resolve().parents[1]
    services = root / 'Auto7z_WPF' / 'Auto7z_WPF' / 'Services'
    native = root / 'Auto7zShell' / 'src' / 'ShellExtension.cpp'
    yield from _managed(*(_code((services / name).read_text(encoding='utf-8'))
                          for name in ('TaskStateService.cs', 'DataDirectoryMover.cs', 'SevenZipService.cs')))
    for name, ok in native_capacity_checks(_code(native.read_text(encoding='utf-8'))):
        yield 'B6 ' + name, ok
    path = 'A\U0001f4e6'
    good = 'LOADED\r\nPATH_OK=True\r\nGOT_LEN=3 EXPECT_LEN=3\r\n'
    yield 'E2 load evidence', path_probe_ok(0, good, path) and not any(
        path_probe_ok(rc, text, path) for rc, text in (
            (1, good), (0, good.replace('True', 'False')), (0, good.replace('LEN=3', 'LEN=2')),
            (0, good + 'PATH_OK=False'), (0, 'NOT_' + good), (0, '')))


if __name__ == '__main__':
    failures = 0
    print('Static contracts and synthetic data only; no DLL, PIDL, recovery, or deep path executed.')
    for label, passed in checks():
        print('PASS' if passed else 'FAIL', label)
        failures += not passed
    raise SystemExit(1 if failures else 0)
