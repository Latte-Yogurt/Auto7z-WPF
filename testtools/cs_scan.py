"""Read-only text utilities for source checks; not a C# semantic parser."""
import os
from pathlib import Path
import re
import stat


_SKIP = {'bin', 'obj', 'objgui', 'objwatchdog', 'build'}


def _raise(error):
    raise error


def source_files(root, suffixes):
    """Do not let a missing/unreadable tree masquerade as zero findings."""
    root = Path(root)
    for base, dirs, files in os.walk(root, onerror=_raise):
        dirs[:] = sorted(d for d in dirs if d not in _SKIP)
        for name in dirs + sorted(f for f in files if f.endswith(suffixes)):
            path = Path(base) / name
            info = path.lstat()
            if stat.S_ISLNK(info.st_mode) or getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                raise OSError('NO EVIDENCE: linked source: %s' % path)
            if name not in dirs:
                if not stat.S_ISREG(info.st_mode):
                    raise OSError('NO EVIDENCE: not a regular source: %s' % path)
                yield path


# Keep offsets and line numbers so an exception can cover a precise span, not
# a basename, an entire source line or every use of a type in the same file.
_TOKEN = re.compile(r'''//[^\n]*|/\*[\s\S]*?\*/|(?:\$?@|@\$)"(?:""|[^"])*"|\$?"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*' ''', re.X)


def blank(text):
    return re.sub(r'[^\n]', ' ', text)


def code(text, *, strings=False):
    def mask(match):
        token = match[0]
        if token.startswith('/'):
            return blank(token)
        if strings:
            return token
        if token.startswith(('$', '@$')):
            # Retain simple interpolation expressions, not literal prose.
            pieces = list(blank(token))
            for value in re.finditer(r'(?<!\{)\{([^{}\n]+)\}(?!\})', token):
                pieces[value.start(1):value.end(1)] = value[1]
            return ''.join(pieces)
        return blank(token)
    return _TOKEN.sub(mask, text)


_METHOD = re.compile(
    r'\b(?:(?:private|internal|public|protected|static|async|virtual|override|sealed|new)\s+)*'
    r'(?:[\w.<>\[\],?]+\s+)?(?P<name>\w+)\s*\([^;{}()]*\)\s*(?P<body>\{|=>)')


def methods(text):
    """Yield name, start and exclusive end of candidate methods in masked text."""
    for match in _METHOD.finditer(text):
        if match['name'] in ('if', 'for', 'while', 'foreach', 'catch', 'switch', 'lock', 'using'):
            continue
        if match['body'] == '=>':
            end = text.find(';', match.end())
            if end != -1:
                yield match['name'], match.start(), end + 1
            continue
        depth = 1
        for brace in re.finditer(r'[{}]', text[match.end():]):
            depth += 1 if brace[0] == '{' else -1
            if not depth:
                yield match['name'], match.start(), match.end() + brace.end()
                break
