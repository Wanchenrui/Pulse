"""Offline counterexample search for the optional frame regularity veto."""
import argparse
import csv
import subprocess
from collections import Counter, defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parent
GROUPS = [
    ('exact', 1, 0, 14400), ('caps', 8, 6111, 42240),
    ('controls', 8, 6111, 11880), ('holdout', 8, 9817, 17120),
]
FEATURES = ['moved', 'exact', 'half', 'narrow', 'separated']
RESULTS = ['pre', 'guard', 'severe', 'positive', 'negative', 'other']


def validate(ok, name):
    if not ok:
        raise ValueError(name)


def summarize(runs, output):
    groups = defaultdict(Counter)
    for path, expected in runs:
        count = 0
        with path.open(encoding='utf-8-sig', newline='') as src:
            for row in csv.DictReader(src):
                count += 1
                result = row['result']
                validate(result in RESULTS, result)
                for dim in ('all', 'phase', 'target', 'jitter', 'reduction'):
                    key = row[dim] if dim != 'all' else '-'
                    c = groups[(row['scenario'], dim, key)]
                    c['trials'] += 1
                    c[result] += 1
                    if result not in ('positive', 'other', 'negative'):
                        continue
                    c['scored'] += 1
                    for feature in FEATURES:
                        if row[feature] == '1':
                            c[feature+'Scored'] += 1
                            if result != 'other':
                                c[feature+result.capitalize()] += 1
        validate(count == expected, f'{path.name}: expected {expected}, got {count}')
    labels = ['trials','pre','guard','severe','scored','positive','negative','other']
    labels += [f+s for f in FEATURES for s in ('Scored','Positive','Negative')]
    with output.open('x', encoding='utf-8-sig', newline='') as dest:
        writer = csv.writer(dest)
        writer.writerow(['scenario', 'dimension', 'key', *labels])
        for key,c in sorted(groups.items()):
            validate(c['trials'] == sum(c[k] for k in RESULTS), key)
            validate(c['scored'] == c['positive']+c['negative']+c['other'], key)
            validate(all(c[f+'Positive'] <= c['positive'] for f in FEATURES), key)
            writer.writerow([*key, *[c[f] for f in labels]])
    return {scenario:counts for (scenario,dim,_),counts in groups.items() if dim == 'all'}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--out', type=Path, required=True, help='A new output directory')
    parser.add_argument('--source', help='Optional NuGet source')
    args = parser.parse_args()
    out = args.out.resolve()
    out.mkdir(exist_ok=False, parents=True)
    raw = out / 'raw'
    raw.mkdir()
    dll = out / 'run' / 'Regularity.dll'
    build = ['dotnet','build', str(ROOT / 'Regularity.csproj'), '-c','Release','-m:1',
        '-p:UseSharedCompilation=false','-p:SelfContained=false',
        f'-p:BaseIntermediateOutputPath={out / "obj"}/', f'-p:BaseOutputPath={out / "bin"}/',
        '-o', str(dll.parent)]
    if args.source:
        build += ['--source', args.source]
    subprocess.run(build, check=True)
    paths = []
    for name,n,offset,count in GROUPS:
        dest = raw / (name+'.csv')
        subprocess.run(['dotnet',str(dll),str(n),str(offset),name,str(dest)],check=True)
        paths.append((dest,count))
        print(name, count, flush=True)
    baseline = summarize(paths[:3], out/'main.csv')
    holdout = summarize(paths[3:], out/'holdout.csv')
    for table,scenario,positive,narrow in [
        (baseline,'exact109',334,334), (baseline,'exact116',0,0),
        (baseline,'capOrRegained',7920,5104), (baseline,'oldCapChange',6761,0),
        (holdout,'lowerVariation',2782,1142),(holdout,'alternating',3057,1065)]:
        c = table[scenario]
        validate((c['positive'],c['narrowPositive']) == (positive,narrow), scenario)
    print('PASS',sum(n for _,n in paths),'trajectories')


if __name__ == '__main__':
    main()

