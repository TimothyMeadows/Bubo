"""Exercise public CLI failures before side effects, identities and resource tampering.

Uses synthetic local policy only. No native tools, model downloads or generation.
"""
from pathlib import Path
import argparse
import hashlib
import json
import shutil
import subprocess
import tempfile

ROOT=Path(__file__).resolve().parents[1]

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--cli',type=Path,default=ROOT/'artifacts/bubo/bubo.dll')
    args=parser.parse_args()
    cli=args.cli.resolve()
    assert cli.is_file(),'Build the CLI explicitly first.'
    parent=ROOT/'.bubo/cli-contract'; parent.mkdir(parents=True,exist_ok=True)
    work=Path(tempfile.mkdtemp(prefix='run-',dir=parent))
    project=work/'project'; project.mkdir()
    checks=[]
    def check(value,message):
        assert value,message
        checks.append(message)
        print('PASS:',message,flush=True)
    def invoke(arguments,expected=None,selected=cli):
        command=['dotnet',str(selected)] if selected.suffix=='.dll' else [str(selected)]
        result=subprocess.run([*command,*arguments],cwd=ROOT,capture_output=True,text=True,encoding='utf-8',timeout=30)
        record={'arguments':arguments,'exitCode':result.returncode,'stdout':result.stdout,'stderr':result.stderr}
        (work/f'call-{len(list(work.glob("call-*.json"))):03d}.json').write_text(json.dumps(record,indent=2)+'\n',encoding='utf-8')
        value=json.loads(result.stdout)
        if expected:
            check(result.returncode!=0 and value['status']=='failed' and expected in value['error'],expected)
        else:
            check(result.returncode==0,'public capabilities succeeds')
        return value
    capabilities=invoke(['capabilities','--api-version','2'])
    check(capabilities['apiVersions']==[2] and {b['id'] for b in capabilities['mediaBackends']}=={'flux-schnell','stable-audio-open','ace-step-turbo','qwen3-tts-customvoice','qwen3-tts-base'},'API and implemented direct-media capability identities')
    check('media' in capabilities['workflows'] and all(b['maximumBatch']==4 for b in capabilities['mediaBackends']),'media workflow advertises finite backend batches')
    performance = capabilities['performance']
    check('model-to-performance' in capabilities['workflows']
          and {'compose', 'prepare-rig', 'calibrate', 'bake', 'verify-package'} <= set(performance['operations'])
          and performance['schemaVersions']['package'] == 'hephaera-performance-package/v1'
          and performance['schemaVersions']['calibration'] == 'bubo-performance-calibration-plan/v1'
          and performance['schemaVersions']['morphGeometry'] == 'bubo-performance-morph-geometry/v1',
          'additive performance operations, package identity and morph geometry evidence')
    check(performance['phaserAtlasBake'] == {
        'engine': 'PHASERJS', 'handoff': 'hephaera-performance-atlas/v1',
        'module': 'resources/model-to-performance/engines/phaserjs-atlas.mjs', 'mode': 'offline'},
        'Phaser atlas preparation is an offline receiving module')
    live = performance['audio2FaceLive']
    check('stream' in performance['operations'] and live['operation'] == 'stream'
          and live['profile'] == 'audio2face-3d-regression' and live['transport'] == 'local-named-pipe'
          and live['endpointPrefix'] == performance['bufferedPlayback']['endpointPrefix']
          and live['input'] == 'authorized-completed-mono-wav' and live['requiresStreamingWorkerBuild'] is True
          and live['terminalClaim'] is True
          and live['cooperativeStopEvidence'] is True
          and set(live['supportedTargets']) == {'win-x64', 'linux-x64'}
          and all(live[key] is False for key in ('installed', 'verified', 'smokeTested', 'qualified', 'liveSynthesis')),
          'incremental provider capability is opt-in and makes no qualification claim')
    check({'Bubo.Performance.Domain.dll', 'Bubo.Performance.Application.dll', 'Bubo.Performance.Infrastructure.dll'}
          <= set(capabilities['build']['assemblies']), 'performance assemblies have exact build identities')
    check(all(len(value)==64 for value in capabilities['build']['assemblies'].values()),'all shipped assemblies have build identities')
    old_api=invoke(['capabilities','--api-version','1'],'Explicit --api-version 2')
    check(old_api['apiVersion']==2,'API1 rejection identifies current execution API2')
    invoke(['capabilities','--api-version','999'],'Explicit --api-version 2')
    invoke(['capabilities','--api-version','2','--api-version','2'],'Duplicate option')
    invoke(['proof-to-model','finish','--api-version','2','--callback','arbitrary.py'],'Unknown or inapplicable option')
    def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()
    policy=project/'policy.json'; policy.write_text('{"kind":"owned-contract-fixture"}\n',encoding='utf-8')
    context={'schemaVersion':'bubo-host-context/v1','projectRoot':str(project),'task':'contract',
        'roots':{'state':'state','staging':'staging','tools':['tools'],'inputs':['inputs'],'outputs':['outputs']},
        'policy':{'pipeline':'PROOF_TO_MODEL','styleSha256':sha(policy),'engine':{'effectiveEngine':'THREEJS',
            'selectionSource':'default','definitionSha256':'a'*64,'registrySha256':'b'*64,'contractSha256':None},'libraries':[]},
        'references':[{'path':'policy.json','sha256':sha(policy),'kind':'policy'}],'tools':[],
        'budgets':{'timeoutSeconds':30,'maxLogBytes':1048576},'permissions':{'promotion':False,'provisioning':False}}
    context_path=project/'context.json'
    def write_context(): context_path.write_text(json.dumps(context,indent=2)+'\n',encoding='utf-8')
    write_context()
    common=['--api-version','2','--root',str(project),'--host-context',str(context_path)]
    original_policy=context['policy']
    context['roots']['state']='inspection-state'
    context['policy']={'purpose':'read-only-blender-inspection','receipt':{'path':'policy.json','sha256':sha(policy)}}
    write_context()
    invoke(['proof-to-model','status',*common,'--manifest','state/old.json'],'Inspection-only context cannot execute an asset workflow')
    invoke(['blender-inspection','inspect',*common,'--manifest','unregistered.json'],'matching registered host reference')
    context['policy']['pipeline']='BLENDER'; write_context()
    invoke(['blender-inspection','inspect',*common],'must not assert art or engine selections')
    del context['policy']['pipeline']; context['permissions']['provisioning']=True; write_context()
    invoke(['blender-inspection','inspect',*common],'cannot authorize provisioning or promotion')
    context['permissions']['provisioning']=False; context['policy']=original_policy; context['roots']['state']='state'; write_context()
    invoke(['media','inspect',*common,'--manifest','unregistered.json'],'requires a local-media purpose context')
    context['policy']={'purpose':'local-media','pipeline':'LOCAL','media':{'path':'policy.json','sha256':sha(policy)}};write_context()
    invoke(['proof-to-model','status',*common,'--manifest','unregistered.json'],'Local-media context cannot execute an asset workflow')
    inputs=project/'inputs';inputs.mkdir();request=inputs/'media.json';request.write_text('{}\n')
    context['references'].append({'path':'inputs/media.json','sha256':sha(request),'kind':'input'});write_context()
    invoke(['media','inspect',*common,'--manifest','inputs/media.json','--load','false'],'--load accepts only true')
    check(not (project/'state').exists() and not (project/'staging').exists(),'media purpose/option failures create no execution or output')
    context['references'].pop();context['policy']=original_policy;write_context()
    invoke(['proof-to-model','preprocess',*common,'--mode','single-view-diagnostic','--manifest','state/missing.json'],'Could not find')
    invoke(['model-to-action','init',*common,'--asset','owned','--version','v1','--manifest','state/custom.json'],'Action init requires its canonical manifest path')
    check(not (project/'state').exists() and not (project/'staging').exists(),'noncanonical action init rejects before any workflow write')
    invoke(['proof-to-model','setup',*common,'--execute'],'does not permit explicit provisioning')
    invoke(['proof-to-model','setup',*common,'--execute','false'],'--execute accepts only the explicit true flag')
    invoke(['proof-to-model','promote',*common,'--destination','outputs/model'],'does not permit promotion')
    del context['policy']['engine']['definitionSha256']; write_context()
    invoke(['model-to-animation','status',*common,'--manifest','state/old.json'],'requires explicit host engine definitionSha256')
    context['policy']['engine']['definitionSha256']='a'*64; write_context()
    state=project/'state'; state.mkdir()
    manifest=state/'old.json'; manifest.write_text(json.dumps({'task':'contract'})+'\n',encoding='utf-8')
    before=manifest.read_bytes()
    invoke(['proof-to-model','status',*common,'--manifest','state/old.json'],'initialize a new asset version')
    check(manifest.read_bytes()==before and not (state/'bubo-executions').exists(),'historical manifest rejection preserves evidence and creates no execution')
    fingerprint={key:context['policy'][key] for key in ('pipeline','styleSha256','engine','libraries')}
    old={'task':'contract','hostPolicySha256':hashlib.sha256(json.dumps(fingerprint,sort_keys=True,separators=(',',':')).encode()).hexdigest(),
         'runtimeBuildSha256':'0'*64}
    manifest.write_text(json.dumps(old)+'\n',encoding='utf-8'); before=manifest.read_bytes()
    invoke(['proof-to-model','status',*common,'--manifest','state/old.json'],'Bubo build identity changed')
    check(manifest.read_bytes()==before,'changed runtime build cannot reuse or rewrite prior approvals')
    isolated=work/'runtime'; shutil.copytree(cli.parent,isolated)
    launch=isolated/'bubo.runtimeconfig.json'
    launch.write_bytes(launch.read_bytes()+b'\n')
    changed=invoke(['capabilities','--api-version','2'],selected=isolated/cli.name)
    check(changed['build']!=capabilities['build'],'launch configuration changes the runtime build identity')
    old['runtimeBuildSha256']=hashlib.sha256(json.dumps(capabilities['build'],separators=(',',':')).encode()).hexdigest()
    manifest.write_text(json.dumps(old)+'\n',encoding='utf-8')
    invoke(['proof-to-model','status',*common,'--manifest','state/old.json'],'Bubo build identity changed',isolated/cli.name)
    resource=isolated/'resources/blender/inspect-blender-scene.py'
    resource.write_bytes(resource.read_bytes()+b'\n# altered fixture bytes\n')
    invoke(['capabilities','--api-version','2'],'audited resource is missing or changed',isolated/cli.name)
    (work/'summary.json').write_text(json.dumps({'checks':len(checks),'passed':True,'nativeExecution':False,'cliSha256':sha(cli)},indent=2)+'\n',encoding='utf-8')
    print('PASS:',len(checks),'CLI contract assertions;',work/'summary.json')

if __name__=='__main__': main()
