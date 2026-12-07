#!/usr/bin/env python3
"""Real pinned Slang lexer/syntax gate for the closed emitted surface; strict 2001 compilation is separate."""
import hashlib
import json
from pathlib import Path
import platform
import sys
import pyslang as sl


def main():
    if len(sys.argv)!=3: raise ValueError('Explicit bounded request/profile required')
    request_path,profile_path=map(Path,sys.argv[1:]);request_bytes=request_path.read_bytes()
    if len(request_bytes)>65536 or profile_path.stat().st_size>32768:raise ValueError('Envelope budget')
    request=json.loads(request_bytes);profile=json.loads(profile_path.read_bytes())
    if set(request)!={'schema','files'} or request['schema']!='chdl.verilog.dialect-input.v1' or not 1<=len(request['files'])<=64:raise ValueError('Closed input schema')
    if platform.python_version()!='3.14.6' or sl.__version__!='12.1.0':raise ValueError('Qualified frontend mismatch')
    allowed_tokens=set(profile['allowedTokens']);allowed_nodes=set(profile['allowedSyntax']);counts={};nodes={};files=[];total=0;token_count=0;node_count=0
    sm=sl.SourceManager();owners=[];trees=[];diagnostic=None;status='Checked'
    def location(name,data,offset,length=1):
        prefix=data[:offset];last=prefix.rfind(b'\n');return dict(file=name,startByte=offset,lengthBytes=min(length,len(data)-offset),line=prefix.count(b'\n')+1,column=offset-last)
    def reject(code,message,name,data,offset,dialect=True):
        nonlocal diagnostic,status
        if diagnostic is None:diagnostic=dict(code=code,message=message,generated=location(name,data,offset));status='DialectRejected' if dialect else 'CompileFailed'
    for row in request['files']:
        if set(row)!={'path','sha256','byteLength'}:raise ValueError('Closed file schema')
        name=row['path'];p=Path(name)
        if p.is_absolute() or '..' in p.parts or '\\' in name or not name.endswith('.v'):raise ValueError('Closed source path')
        data=p.read_bytes();total+=len(data)
        if len(data)!=row['byteLength'] or total>profile['maxInputBytes'] or hashlib.sha256(data).hexdigest()!=row['sha256']:raise ValueError('Actual file hash/byte mismatch')
        text=data.decode('utf-8');buffer=sm.assignText(name,text);allocator=sl.BumpAllocator();diags=sl.Diagnostics();lexer=sl.parsing.Lexer(buffer,allocator,diags,sm);tokens=[]
        while True:
            token=lexer.lex();kind=str(token.kind).split('.')[-1];tokens.append(token);counts[kind]=counts.get(kind,0)+1;token_count+=1
            if token_count>profile['maxTokens']:raise ValueError('Lexer work cap')
            if kind not in allowed_tokens:reject('DialectToken','Outside closed Verilog-2001 emitted token profile: '+kind,name,data,token.location.offset)
            if token.kind==sl.parsing.TokenKind.EndOfFile:break
        owners.append((buffer,allocator,diags,lexer,tokens))
        # Check actual lexer tokens before preprocessing; no include/macro/library lookup can occur.
        directive_indices=set()
        for i,t in enumerate(tokens):
            if t.kind!=sl.parsing.TokenKind.Directive:continue
            raw=t.rawText
            if raw=='`timescale':
                following=[x.rawText for x in tokens[i+1:i+4]];directive_indices.update(range(i+1,i+4))
                if following!=['1fs','/','1fs']:reject('TimeDirective','Only the exact 1fs/1fs directive is admitted',name,data,t.location.offset)
            elif raw=='`default_nettype':
                directive_indices.add(i+1)
                if i+1>=len(tokens) or tokens[i+1].rawText!='none':reject('NettypeDirective','Only default_nettype none is admitted',name,data,t.location.offset)
            else:
                diagnostic=None  # Preprocessing rejection takes priority and prevents any parser/compiler search.
                reject('ClosedPreprocessing','Includes, macros and other directives are outside the closed emitted source set',name,data,t.location.offset)
        for i,t in enumerate(tokens):
            if str(t.kind).split('.')[-1]=='TimeLiteral' and i not in directive_indices:reject('DialectTimeLiteral','Time literals are permitted only in the exact timescale directive',name,data,t.location.offset)
        if diagnostic is not None:continue
        if any(d.isError() for d in diags):
            d=next(d for d in diags if d.isError());reject('LexerSyntax','Malformed emitted lexical input',name,data,d.location.offset,False);continue
        opts=sl.parsing.PreprocessorOptions();opts.languageVersion=sl.LanguageVersion.v1364_2005;opts.maxIncludeDepth=1
        tree=sl.syntax.SyntaxTree.fromFiles([name],sm,sl.Bag([opts]));trees.append(tree)
        for d in tree.diagnostics:
            if d.isError():reject('Syntax','Malformed emitted syntax: '+str(d.code).split('.')[-1],name,data,d.location.offset,False)
        if diagnostic is not None:continue
        assignment_left_ranges=[]
        def visit(node):
            nonlocal node_count
            if not isinstance(node,sl.syntax.SyntaxNode):return
            kind=str(node.kind).split('.')[-1]
            if kind=='ContinuousAssign':
                for assignment in node.assignments:
                    if isinstance(assignment,sl.syntax.SyntaxNode):assignment_left_ranges.append((assignment.left.sourceRange.start.offset,assignment.left.sourceRange.end.offset))
            nodes[kind]=nodes.get(kind,0)+1;node_count+=1
            if node_count>profile['maxSyntaxNodes']:raise ValueError('Syntax work cap')
            if kind not in allowed_nodes:reject('DialectSyntax','Outside closed emitted Verilog-2001 syntax profile: '+kind,name,data,node.sourceRange.start.offset)
        tree.root.visit(visit)
        # An undeclared continuous-assignment target would create an implicit net in a relaxed tool.
        # Inspect the actual syntax LHS and Slang semantic diagnostic; unrelated RHS/module errors remain CompileFailed.
        if diagnostic is None:
            compilation=sl.ast.Compilation();compilation.addSyntaxTree(tree)
            for d in compilation.getAllDiagnostics():
                if str(d.code)=='DiagCode(UndeclaredIdentifier)' and any(a<=d.location.offset<b for a,b in assignment_left_ranges):
                    reject('ImplicitNet','Implicit continuous-assignment nets are outside the closed declared symbol profile',name,data,d.location.offset)
        files.append(row)
    print(json.dumps(dict(schema='chdl.verilog.dialect-evidence.v1',status=status,frontend='pyslang-12.1.0',parserMode='v1364_2005',strict2001Claim=False,files=files,tokenCount=token_count,syntaxNodeCount=node_count,tokens=counts,syntax=nodes,diagnostic=diagnostic),sort_keys=True,separators=(',',':')))


if __name__=='__main__':main()
