namespace Rokat.Client.Core.Text;

/// <summary>Provides the offline Unicode 17.0 emoji catalog with English CLDR 48 search annotations.</summary>
public static partial class EmojiCatalog
{
    // Sources: https://www.unicode.org/Public/17.0.0/emoji/emoji-test.txt
    // https://github.com/unicode-org/cldr/tree/release-48/common/annotations
    // https://github.com/unicode-org/cldr/tree/release-48/common/annotationsDerived
    // Fully qualified sequences without skin tone variations or standalone components are shown by default.
    // The video game entry also retains Rokat's English gamepad and gaming aliases.
    private const string Data = """
                                😀	Smileys	grinning face	cheerful | cheery | face | grin | grinning | happy | laugh | nice | smile | smiling | teeth
                                😃	Smileys	grinning face with big eyes	awesome | big | eyes | face | grin | grinning | happy | mouth | open | smile | smiling | teeth | yay
                                😄	Smileys	grinning face with smiling eyes	eye | eyes | face | grin | grinning | happy | laugh | lol | mouth | open | smile | smiling
                                😁	Smileys	beaming face with smiling eyes	beaming | eye | eyes | face | grin | grinning | happy | nice | smile | smiling | teeth
                                😆	Smileys	grinning squinting face	closed | eyes | face | grinning | haha | hahaha | happy | laugh | lol | mouth | open | rofl | smile | smiling | squinting
                                😅	Smileys	grinning face with sweat	cold | dejected | excited | face | grinning | mouth | nervous | open | smile | smiling | stress | stressed | sweat
                                🤣	Smileys	rolling on the floor laughing	crying | face | floor | funny | haha | happy | hehe | hilarious | joy | laugh | lmao | lol | rofl | roflmao | rolling | tear
                                😂	Smileys	face with tears of joy	crying | face | feels | funny | haha | happy | hehe | hilarious | joy | laugh | lmao | lol | rofl | roflmao | tear
                                🙂	Smileys	slightly smiling face	face | happy | slightly | smile | smiling
                                🙃	Smileys	upside-down face	face | hehe | smile | upside-down
                                🫠	Smileys	melting face	disappear | dissolve | embarrassed | face | haha | heat | hot | liquid | lol | melt | melting | sarcasm | sarcastic
                                😉	Smileys	winking face	face | flirt | heartbreaker | sexy | slide | tease | wink | winking | winks
                                😊	Smileys	smiling face with smiling eyes	blush | eye | eyes | face | glad | satisfied | smile | smiling
                                😇	Smileys	smiling face with halo	angel | angelic | angels | blessed | face | fairy | fairytale | fantasy | halo | happy | innocent | peaceful | smile | smiling | spirit | tale
                                🥰	Smileys	smiling face with hearts	3 | adore | crush | face | heart | hearts | ily | love | romance | smile | smiling | you
                                😍	Smileys	smiling face with heart-eyes	143 | bae | eye | face | feels | heart-eyes | hearts | ily | kisses | love | romance | romantic | smile | xoxo
                                🤩	Smileys	star-struck	excited | eyes | face | grinning | smile | star | star-struck | starry-eyed | wow
                                😘	Smileys	face blowing a kiss	adorbs | bae | blowing | face | flirt | heart | ily | kiss | love | lover | miss | muah | romantic | smooch | xoxo | you
                                😗	Smileys	kissing face	143 | date | dating | face | flirt | ily | kiss | love | smooch | smooches | xoxo | you
                                ☺️	Smileys	smiling face	face | happy | outlined | relaxed | smile | smiling
                                😚	Smileys	kissing face with closed eyes	143 | bae | blush | closed | date | dating | eye | eyes | face | flirt | ily | kisses | kissing | smooches | xoxo
                                😙	Smileys	kissing face with smiling eyes	143 | closed | date | dating | eye | eyes | face | flirt | ily | kiss | kisses | kissing | love | night | smile | smiling
                                🥲	Smileys	smiling face with tear	face | glad | grateful | happy | joy | pain | proud | relieved | smile | smiley | smiling | tear | touched
                                😋	Smileys	face savoring food	delicious | eat | face | food | full | hungry | savor | smile | smiling | tasty | um | yum | yummy
                                😛	Smileys	face with tongue	awesome | cool | face | nice | party | stuck-out | sweet | tongue
                                😜	Smileys	winking face with tongue	crazy | epic | eye | face | funny | joke | loopy | nutty | party | stuck-out | tongue | wacky | weirdo | wink | winking | yolo
                                🤪	Smileys	zany face	crazy | eye | eyes | face | goofy | large | small | zany
                                😝	Smileys	squinting face with tongue	closed | eye | eyes | face | gross | horrible | omg | squinting | stuck-out | taste | tongue | whatever | yolo
                                🤑	Smileys	money-mouth face	face | money | money-mouth | mouth | paid
                                🤗	Smileys	smiling face with open hands	face | hands | hug | hugging | open | smiling
                                🤭	Smileys	face with hand over mouth	face | giggle | giggling | hand | mouth | oops | realization | secret | shock | sudden | surprise | whoops
                                🫢	Smileys	face with open eyes and hand over mouth	amazement | awe | disbelief | embarrass | eyes | face | gasp | hand | mouth | omg | open | over | quiet | scared | shock | surprise
                                🫣	Smileys	face with peeking eye	captivated | embarrass | eye | face | hide | hiding | peek | peeking | peep | scared | shy | stare
                                🤫	Smileys	shushing face	face | quiet | shh | shush | shushing
                                🤔	Smileys	thinking face	chin | consider | face | hmm | ponder | pondering | thinking | wondering
                                🫡	Smileys	saluting face	face | good | luck | ma’am | OK | respect | salute | saluting | sir | troops | yes
                                🤐	Smileys	zipper-mouth face	face | keep | mouth | quiet | secret | shut | zip | zipper | zipper-mouth
                                🤨	Smileys	face with raised eyebrow	disapproval | disbelief | distrust | emoji | eyebrow | face | hmm | mild | raised | skeptic | skeptical | skepticism | surprise | what
                                😐	Smileys	neutral face	awkward | blank | deadpan | expressionless | face | fine | jealous | meh | neutral | oh | shade | straight | unamused | unhappy | unimpressed | whatever
                                😑	Smileys	expressionless face	awkward | dead | expressionless | face | fine | inexpressive | jealous | meh | not | oh | omg | straight | uh | unhappy | unimpressed | whatever
                                😶	Smileys	face without mouth	awkward | blank | expressionless | face | mouth | mouthless | mute | quiet | secret | silence | silent | speechless
                                🫥	Smileys	dotted line face	depressed | disappear | dotted | face | hidden | hide | introvert | invisible | line | meh | whatever | wtv
                                😶‍🌫️	Smileys	face in clouds	absentminded | clouds | face | fog | head
                                😏	Smileys	smirking face	boss | dapper | face | flirt | homie | kidding | leer | shade | slick | sly | smirk | smug | snicker | suave | suspicious | swag
                                😒	Smileys	unamused face	... | bored | face | fine | jealous | jel | jelly | pissed | smh | ugh | uhh | unamused | unhappy | weird | whatever
                                🙄	Smileys	face with rolling eyes	eyeroll | eyes | face | rolling | shade | ugh | whatever
                                😬	Smileys	grimacing face	awk | awkward | dentist | face | grimace | grimacing | grinning | smile | smiling
                                😮‍💨	Smileys	face exhaling	blow | blowing | exhale | exhaling | exhausted | face | gasp | groan | relief | sigh | smiley | smoke | whisper | whistle
                                🤥	Smileys	lying face	face | liar | lie | lying | pinocchio
                                🫨	Smileys	shaking face	crazy | daze | earthquake | face | omg | panic | shaking | shock | surprise | vibrate | whoa | wow
                                🙂‍↔️	Smileys	head shaking horizontally	head | horizontally | no | shake | shaking
                                🙂‍↕️	Smileys	head shaking vertically	head | nod | shaking | vertically | yes
                                😌	Smileys	relieved face	calm | face | peace | relief | relieved | zen
                                😔	Smileys	pensive face	awful | bored | dejected | died | disappointed | face | losing | lost | pensive | sad | sucks
                                😪	Smileys	sleepy face	crying | face | good | night | sad | sleep | sleeping | sleepy | tired
                                🤤	Smileys	drooling face	drooling | face
                                😴	Smileys	sleeping face	bed | bedtime | face | good | goodnight | nap | night | sleep | sleeping | tired | whatever | yawn | zzz
                                🫩	Smileys	face with bags under eyes	bags | bored | exhausted | eyes | face | fatigued | late | sleepy | tired | weary
                                😷	Smileys	face with medical mask	cold | dentist | dermatologist | doctor | dr | face | germs | mask | medical | medicine | sick
                                🤒	Smileys	face with thermometer	face | ill | sick | thermometer
                                🤕	Smileys	face with head-bandage	bandage | face | head-bandage | hurt | injury | ouch
                                🤢	Smileys	nauseated face	face | gross | nasty | nauseated | sick | vomit
                                🤮	Smileys	face vomiting	barf | ew | face | gross | puke | sick | spew | throw | up | vomit | vomiting
                                🤧	Smileys	sneezing face	face | fever | flu | gesundheit | sick | sneeze | sneezing
                                🥵	Smileys	hot face	dying | face | feverish | heat | hot | panting | red-faced | stroke | sweating | tongue
                                🥶	Smileys	cold face	blue | blue-faced | cold | face | freezing | frostbite | icicles | subzero | teeth
                                🥴	Smileys	woozy face	dizzy | drunk | eyes | face | intoxicated | mouth | tipsy | uneven | wavy | woozy
                                😵	Smileys	face with crossed-out eyes	crossed-out | dead | dizzy | eyes | face | feels | knocked | out | sick | tired
                                😵‍💫	Smileys	face with spiral eyes	confused | dizzy | eyes | face | hypnotized | omg | smiley | spiral | trouble | whoa | woah | woozy
                                🤯	Smileys	exploding head	blown | explode | exploding | head | mind | mindblown | no | shocked | way
                                🤠	Smileys	cowboy hat face	cowboy | cowgirl | face | hat
                                🥳	Smileys	partying face	bday | birthday | celebrate | celebration | excited | face | happy | hat | hooray | horn | party | partying
                                🥸	Smileys	disguised face	disguise | eyebrow | face | glasses | incognito | moustache | mustache | nose | person | spy | tache | tash
                                😎	Smileys	smiling face with sunglasses	awesome | beach | bright | bro | chilling | cool | face | rad | relaxed | shades | slay | smile | style | sunglasses | swag | win
                                🤓	Smileys	nerd face	brainy | clever | expert | face | geek | gifted | glasses | intelligent | nerd | smart
                                🧐	Smileys	face with monocle	classy | face | fancy | monocle | rich | stuffy | wealthy
                                😕	Smileys	confused face	befuddled | confused | confusing | dunno | face | frown | hm | meh | not | sad | sorry | sure
                                🫤	Smileys	face with diagonal mouth	confused | confusion | diagonal | disappointed | doubt | doubtful | face | frustrated | frustration | meh | mouth | skeptical | unsure | whatever | wtv
                                😟	Smileys	worried face	anxious | butterflies | face | nerves | nervous | sad | stress | stressed | surprised | worried | worry
                                🙁	Smileys	slightly frowning face	face | frown | frowning | sad | slightly
                                ☹️	Smileys	frowning face	face | frown | frowning | sad
                                😮	Smileys	face with open mouth	believe | face | forgot | mouth | omg | open | shocked | surprised | sympathy | unbelievable | unreal | whoa | wow | you
                                😯	Smileys	hushed face	epic | face | hushed | omg | stunned | surprised | whoa | woah
                                😲	Smileys	astonished face	astonished | cost | face | no | omg | shocked | totally | way
                                😳	Smileys	flushed face	amazed | awkward | crazy | dazed | dead | disbelief | embarrassed | face | flushed | geez | heat | hot | impressed | jeez | what | wow
                                🫪	Smileys	distorted face	anxiety | bloated | panic | shocked | surprised | vulnerable
                                🥺	Smileys	pleading face	begging | big | eyes | face | mercy | not | pleading | please | pretty | puppy | sad | why
                                🥹	Smileys	face holding back tears	admiration | aww | back | cry | embarrassed | face | feelings | grateful | gratitude | holding | joy | please | proud | resist | sad | tears
                                😦	Smileys	frowning face with open mouth	caught | face | frown | frowning | guard | mouth | open | scared | scary | surprise | what | wow
                                😧	Smileys	anguished face	anguished | face | forgot | scared | scary | stressed | surprise | unhappy | what | wow
                                😨	Smileys	fearful face	afraid | anxious | blame | face | fear | fearful | scared | worried
                                😰	Smileys	anxious face with sweat	anxious | blue | cold | eek | face | mouth | nervous | open | rushed | scared | sweat | yikes
                                😥	Smileys	sad but relieved face	anxious | call | close | complicated | disappointed | face | not | relieved | sad | sweat | time | whew
                                😢	Smileys	crying face	awful | cry | crying | face | feels | miss | sad | tear | triste | unhappy
                                😭	Smileys	loudly crying face	bawling | cry | crying | face | loudly | sad | sob | tear | tears | unhappy
                                😱	Smileys	face screaming in fear	epic | face | fear | fearful | munch | scared | scream | screamer | screaming | shocked | surprised | woah
                                😖	Smileys	confounded face	annoyed | confounded | confused | cringe | distraught | face | feels | frustrated | mad | sad
                                😣	Smileys	persevering face	concentrate | concentration | face | focus | headache | persevere | persevering
                                😞	Smileys	disappointed face	awful | blame | dejected | disappointed | face | fail | losing | sad | unhappy
                                😓	Smileys	downcast face with sweat	close | cold | downcast | face | feels | headache | nervous | sad | scared | sweat | yikes
                                😩	Smileys	weary face	crying | face | fail | feels | hungry | mad | nooo | sad | sleepy | tired | unhappy | weary
                                😫	Smileys	tired face	cost | face | feels | nap | sad | sneeze | tired
                                🥱	Smileys	yawning face	bedtime | bored | face | goodnight | nap | night | sleep | sleepy | tired | whatever | yawn | yawning | zzz
                                😤	Smileys	face with steam from nose	anger | angry | face | feels | fume | fuming | furious | fury | mad | nose | steam | triumph | unhappy | won
                                😡	Smileys	enraged face	anger | angry | enraged | face | feels | mad | maddening | pouting | rage | red | shade | unhappy | upset
                                😠	Smileys	angry face	anger | angry | blame | face | feels | frustrated | mad | maddening | rage | shade | unhappy | upset
                                🤬	Smileys	face with symbols on mouth	censor | cursing | cussing | face | mad | mouth | pissed | swearing | symbols
                                😈	Smileys	smiling face with horns	demon | devil | evil | face | fairy | fairytale | fantasy | horns | purple | shade | smile | smiling | tale
                                👿	Smileys	angry face with horns	angry | demon | devil | evil | face | fairy | fairytale | fantasy | horns | imp | mischievous | purple | shade | tale
                                💀	Smileys	skull	body | dead | death | face | fairy | fairytale | i’m | lmao | monster | skull | tale | yolo
                                ☠️	Smileys	skull and crossbones	bone | crossbones | dead | death | face | monster | skull
                                💩	Smileys	pile of poo	bs | comic | doo | dung | face | fml | monster | pile | poo | poop | smelly | smh | stink | stinks | stinky | turd
                                🤡	Smileys	clown face	clown | face
                                👹	Smileys	ogre	creature | devil | face | fairy | fairytale | fantasy | mask | monster | ogre | scary | tale
                                👺	Smileys	goblin	angry | creature | face | fairy | fairytale | fantasy | goblin | mask | mean | monster | tale
                                👻	Smileys	ghost	boo | creature | excited | face | fairy | fairytale | fantasy | ghost | halloween | haunting | monster | scary | silly | tale
                                👽	Smileys	alien	alien | creature | extraterrestrial | face | fairy | fairytale | fantasy | monster | space | tale | ufo
                                👾	Smileys	alien monster	alien | creature | extraterrestrial | face | fairy | fairytale | fantasy | game | gamer | games | monster | pixelated | space | tale | ufo
                                🤖	Smileys	robot	face | monster | robot
                                😺	Smileys	grinning cat	animal | cat | face | grinning | mouth | open | smile | smiling
                                😸	Smileys	grinning cat with smiling eyes	animal | cat | eye | eyes | face | grin | grinning | smile | smiling
                                😹	Smileys	cat with tears of joy	animal | cat | face | joy | laugh | laughing | lol | tear | tears
                                😻	Smileys	smiling cat with heart-eyes	animal | cat | eye | face | heart | heart-eyes | love | smile | smiling
                                😼	Smileys	cat with wry smile	animal | cat | face | ironic | smile | wry
                                😽	Smileys	kissing cat	animal | cat | closed | eye | eyes | face | kiss | kissing
                                🙀	Smileys	weary cat	animal | cat | face | oh | surprised | weary
                                😿	Smileys	crying cat	animal | cat | cry | crying | face | sad | tear
                                😾	Smileys	pouting cat	animal | cat | face | pouting
                                🙈	Smileys	see-no-evil monkey	embarrassed | evil | face | forbidden | forgot | gesture | hide | monkey | no | omg | prohibited | scared | secret | smh | watch
                                🙉	Smileys	hear-no-evil monkey	animal | ears | evil | face | forbidden | gesture | hear | listen | monkey | no | not | prohibited | secret | shh | tmi
                                🙊	Smileys	speak-no-evil monkey	animal | evil | face | forbidden | gesture | monkey | no | not | oops | prohibited | quiet | secret | speak | stealth
                                💌	Smileys	love letter	heart | letter | love | mail | romance | valentine
                                💘	Smileys	heart with arrow	143 | adorbs | arrow | cupid | date | emotion | heart | ily | love | romance | valentine
                                💝	Smileys	heart with ribbon	143 | anniversary | emotion | heart | ily | kisses | ribbon | valentine | xoxo
                                💖	Smileys	sparkling heart	143 | emotion | excited | good | heart | ily | kisses | morning | night | sparkle | sparkling | xoxo
                                💗	Smileys	growing heart	143 | emotion | excited | growing | heart | heartpulse | ily | kisses | muah | nervous | pulse | xoxo
                                💓	Smileys	beating heart	143 | beating | cardio | emotion | heart | heartbeat | ily | love | pulsating | pulse
                                💞	Smileys	revolving hearts	143 | adorbs | anniversary | emotion | heart | hearts | revolving
                                💕	Smileys	two hearts	143 | anniversary | date | dating | emotion | heart | hearts | ily | kisses | love | loving | two | xoxo
                                💟	Smileys	heart decoration	143 | decoration | emotion | heart | hearth | purple | white
                                ❣️	Smileys	heart exclamation	exclamation | heart | heavy | mark | punctuation
                                💔	Smileys	broken heart	break | broken | crushed | emotion | heart | heartbroken | lonely | sad
                                ❤️‍🔥	Smileys	heart on fire	burn | fire | heart | love | lust | sacred
                                ❤️‍🩹	Smileys	mending heart	healthier | heart | improving | mending | recovering | recuperating | well
                                ❤️	Smileys	red heart	emotion | heart | love | red
                                🩷	Smileys	pink heart	143 | adorable | cute | emotion | heart | ily | like | love | pink | special | sweet
                                🧡	Smileys	orange heart	143 | heart | orange
                                💛	Smileys	yellow heart	143 | cardiac | emotion | heart | ily | love | yellow
                                💚	Smileys	green heart	143 | emotion | green | heart | ily | love | romantic
                                💙	Smileys	blue heart	143 | blue | emotion | heart | ily | love | romance
                                🩵	Smileys	light blue heart	143 | blue | cute | cyan | emotion | heart | ily | light | like | love | sky | special | teal
                                💜	Smileys	purple heart	143 | bestest | emotion | heart | ily | love | purple
                                🤎	Smileys	brown heart	143 | brown | heart
                                🖤	Smileys	black heart	black | evil | heart | wicked
                                🩶	Smileys	grey heart	143 | emotion | gray | grey | heart | ily | love | silver | slate | special
                                🤍	Smileys	white heart	143 | heart | white
                                💋	Smileys	kiss mark	dating | emotion | heart | kiss | kissing | lips | mark | romance | sexy
                                💯	Smileys	hundred points	100 | a+ | agree | clearly | definitely | faithful | fleek | full | hundred | keep | perfect | point | score | TRUE | truth | yup
                                💢	Smileys	anger symbol	anger | angry | comic | mad | symbol | upset
                                🫯	Smileys	fight cloud	argument | brawl | debate | disagreement | fight | ruckus | wrestle
                                💥	Smileys	collision	bomb | boom | collide | collision | comic | explode
                                💫	Smileys	dizzy	comic | dizzy | shining | shooting | star | stars
                                💦	Smileys	sweat droplets	comic | drip | droplet | droplets | drops | splashing | squirt | sweat | water | wet | work | workout
                                💨	Smileys	dashing away	away | cloud | comic | dash | dashing | fart | fast | go | gone | gotta | running | smoke
                                🕳️	Smileys	hole	hole
                                💬	Smileys	speech balloon	balloon | bubble | comic | dialog | message | sms | speech | talk | text | typing
                                👁️‍🗨️	Smileys	eye in speech bubble	balloon | bubble | eye | speech | witness
                                🗨️	Smileys	left speech bubble	balloon | bubble | dialog | left | speech
                                🗯️	Smileys	right anger bubble	anger | angry | balloon | bubble | mad | right
                                💭	Smileys	thought balloon	balloon | bubble | cartoon | cloud | comic | daydream | decisions | dream | idea | invent | invention | realize | think | thoughts | wonder
                                💤	Smileys	ZZZ	comic | good | goodnight | night | sleep | sleeping | sleepy | tired | zzz
                                👋	People	waving hand	bye | cya | g2g | greetings | gtg | hand | hello | hey | hi | later | outtie | ttfn | ttyl | wave | yo | you
                                🤚	People	raised back of hand	back | backhand | hand | raised
                                🖐️	People	hand with fingers splayed	finger | fingers | hand | raised | splayed | stop
                                ✋	People	raised hand	5 | five | hand | high | raised | stop
                                🖖	People	vulcan salute	finger | hand | hands | salute | Vulcan
                                🫱	People	rightwards hand	hand | handshake | hold | reach | right | rightward | rightwards | shake
                                🫲	People	leftwards hand	hand | handshake | hold | left | leftward | leftwards | reach | shake
                                🫳	People	palm down hand	dismiss | down | drop | dropped | hand | palm | pick | shoo | up
                                🫴	People	palm up hand	beckon | catch | come | hand | hold | know | lift | me | offer | palm | tell
                                🫷	People	leftwards pushing hand	block | five | halt | hand | high | hold | leftward | leftwards | pause | push | pushing | refuse | slap | stop | wait
                                🫸	People	rightwards pushing hand	block | five | halt | hand | high | hold | pause | push | pushing | refuse | rightward | rightwards | slap | stop | wait
                                👌	People	OK hand	awesome | bet | dope | fleek | fosho | got | gotcha | hand | legit | OK | okay | pinch | rad | sure | sweet | three
                                🤌	People	pinched fingers	fingers | gesture | hand | hold | huh | interrogation | patience | pinched | relax | sarcastic | ugh | what | zip
                                🤏	People	pinching hand	amount | bit | fingers | hand | little | pinching | small | sort
                                ✌️	People	victory hand	hand | peace | v | victory
                                🤞	People	crossed fingers	cross | crossed | finger | fingers | hand | luck
                                🫰	People	hand with index finger and thumb crossed	<3 | crossed | expensive | finger | hand | heart | index | love | money | snap | thumb
                                🤟	People	love-you gesture	fingers | gesture | hand | ILY | love | love-you | three | you
                                🤘	People	sign of the horns	finger | hand | horns | rock-on | sign
                                🤙	People	call me hand	call | hand | hang | loose | me | Shaka
                                👈	People	backhand index pointing left	backhand | finger | hand | index | left | point | pointing
                                👉	People	backhand index pointing right	backhand | finger | hand | index | point | pointing | right
                                👆	People	backhand index pointing up	backhand | finger | hand | index | point | pointing | up
                                🖕	People	middle finger	finger | hand | middle
                                👇	People	backhand index pointing down	backhand | down | finger | hand | index | point | pointing
                                ☝️	People	index pointing up	finger | hand | index | point | pointing | this | up
                                🫵	People	index pointing at the viewer	at | finger | hand | index | pointing | poke | viewer | you
                                👍	People	thumbs up	+1 | good | hand | like | thumb | up | yes
                                👎	People	thumbs down	-1 | bad | dislike | down | good | hand | no | nope | thumb | thumbs
                                ✊	People	raised fist	clenched | fist | hand | punch | raised | solidarity
                                👊	People	oncoming fist	absolutely | agree | boom | bro | bruh | bump | clenched | correct | fist | hand | knuckle | oncoming | pound | punch | rock | ttyl
                                🤛	People	left-facing fist	fist | left-facing | leftwards
                                🤜	People	right-facing fist	fist | right-facing | rightwards
                                👏	People	clapping hands	applause | approval | awesome | clap | congrats | congratulations | excited | good | great | hand | homie | job | nice | prayed | well | yay
                                🙌	People	raising hands	celebration | gesture | hand | hands | hooray | praise | raised | raising
                                🫶	People	heart hands	<3 | hands | heart | love | you
                                👐	People	open hands	hand | hands | hug | jazz | open | swerve
                                🤲	People	palms up together	cupped | dua | hands | palms | pray | prayer | together | up | wish
                                🤝	People	handshake	agreement | deal | hand | handshake | meeting | shake
                                🙏	People	folded hands	appreciate | ask | beg | blessed | bow | cmon | five | folded | gesture | hand | high | please | pray | thanks | thx
                                ✍️	People	writing hand	hand | write | writing
                                💅	People	nail polish	bored | care | cosmetics | done | makeup | manicure | nail | polish | whatever
                                🤳	People	selfie	camera | phone | selfie
                                💪	People	flexed biceps	arm | beast | bench | biceps | bodybuilder | bro | curls | flex | gains | gym | jacked | muscle | press | ripped | strong | weightlift
                                🦾	People	mechanical arm	accessibility | arm | mechanical | prosthetic
                                🦿	People	mechanical leg	accessibility | leg | mechanical | prosthetic
                                🦵	People	leg	bent | foot | kick | knee | leg | limb
                                🦶	People	foot	ankle | feet | foot | kick | stomp
                                👂	People	ear	body | ear | ears | hear | hearing | listen | listening | sound
                                🦻	People	ear with hearing aid	accessibility | aid | ear | hard | hearing
                                👃	People	nose	body | nose | noses | nosey | odor | smell | smells
                                🧠	People	brain	brain | intelligent | smart
                                🫀	People	anatomical heart	anatomical | beat | cardiology | heart | heartbeat | organ | pulse | real | red
                                🫁	People	lungs	breath | breathe | exhalation | inhalation | lung | lungs | organ | respiration
                                🦷	People	tooth	dentist | pearly | teeth | tooth | white
                                🦴	People	bone	bone | bones | dog | skeleton | wishbone
                                👀	People	eyes	body | eye | eyes | face | googly | look | looking | omg | peep | see | seeing
                                👁️	People	eye	1 | body | eye | one
                                👅	People	tongue	body | lick | slurp | tongue
                                👄	People	mouth	beauty | body | kiss | kissing | lips | lipstick | mouth
                                🫦	People	biting lip	anxious | bite | biting | fear | flirt | flirting | kiss | lip | lipstick | nervous | sexy | uncomfortable | worried | worry
                                👶	People	baby	babies | baby | children | goo | infant | newborn | pregnant | young
                                🧒	People	child	bright-eyed | child | grandchild | kid | young | younger
                                👦	People	boy	boy | bright-eyed | child | grandson | kid | son | young | younger
                                👧	People	girl	bright-eyed | child | daughter | girl | granddaughter | kid | Virgo | young | younger | zodiac
                                🧑	People	person	adult | person
                                👱	People	person: blond hair	blond | blond-haired | human | person
                                👨	People	man	adult | bro | man
                                🧔	People	person: beard	beard | bearded | person | whiskers
                                🧔‍♂️	People	man: beard	beard | bearded | man | whiskers
                                🧔‍♀️	People	woman: beard	beard | bearded | whiskers | woman
                                👨‍🦰	People	man: red hair	adult | bro | man | red hair
                                👨‍🦱	People	man: curly hair	adult | bro | curly hair | man
                                👨‍🦳	People	man: white hair	adult | bro | man | white hair
                                👨‍🦲	People	man: bald	adult | bald | bro | man
                                👩	People	woman	adult | lady | woman
                                👩‍🦰	People	woman: red hair	adult | lady | red hair | woman
                                🧑‍🦰	People	person: red hair	adult | person | red hair
                                👩‍🦱	People	woman: curly hair	adult | curly hair | lady | woman
                                🧑‍🦱	People	person: curly hair	adult | curly hair | person
                                👩‍🦳	People	woman: white hair	adult | lady | white hair | woman
                                🧑‍🦳	People	person: white hair	adult | person | white hair
                                👩‍🦲	People	woman: bald	adult | bald | lady | woman
                                🧑‍🦲	People	person: bald	adult | bald | person
                                👱‍♀️	People	woman: blond hair	blond | blond-haired | blonde | hair | woman
                                👱‍♂️	People	man: blond hair	blond | blond-haired | hair | man
                                🧓	People	older person	adult | elderly | grandparent | old | person | wise
                                👴	People	old man	adult | bald | elderly | gramps | grandfather | grandpa | man | old | wise
                                👵	People	old woman	adult | elderly | grandma | grandmother | granny | lady | old | wise | woman
                                🙍	People	person frowning	annoyed | disappointed | disgruntled | disturbed | frown | frowning | frustrated | gesture | irritated | person | upset
                                🙍‍♂️	People	man frowning	annoyed | disappointed | disgruntled | disturbed | frown | frowning | frustrated | gesture | irritated | man | upset
                                🙍‍♀️	People	woman frowning	annoyed | disappointed | disgruntled | disturbed | frown | frowning | frustrated | gesture | irritated | upset | woman
                                🙎	People	person pouting	disappointed | downtrodden | frown | grimace | person | pouting | scowl | sulk | upset | whine
                                🙎‍♂️	People	man pouting	disappointed | downtrodden | frown | grimace | man | pouting | scowl | sulk | upset | whine
                                🙎‍♀️	People	woman pouting	disappointed | downtrodden | frown | grimace | pouting | scowl | sulk | upset | whine | woman
                                🙅	People	person gesturing NO	forbidden | gesture | hand | NO | not | person | prohibit
                                🙅‍♂️	People	man gesturing NO	forbidden | gesture | hand | man | NO | not | prohibit
                                🙅‍♀️	People	woman gesturing NO	forbidden | gesture | hand | NO | not | prohibit | woman
                                🙆	People	person gesturing OK	exercise | gesture | gesturing | hand | OK | omg | person
                                🙆‍♂️	People	man gesturing OK	exercise | gesture | gesturing | hand | man | OK | omg
                                🙆‍♀️	People	woman gesturing OK	exercise | gesture | gesturing | hand | OK | omg | woman
                                💁	People	person tipping hand	fetch | flick | flip | gossip | hand | person | sarcasm | sarcastic | sassy | seriously | tipping | whatever
                                💁‍♂️	People	man tipping hand	fetch | flick | flip | gossip | hand | man | sarcasm | sarcastic | sassy | seriously | tipping | whatever
                                💁‍♀️	People	woman tipping hand	fetch | flick | flip | gossip | hand | sarcasm | sarcastic | sassy | seriously | tipping | whatever | woman
                                🙋	People	person raising hand	gesture | hand | here | know | me | person | pick | question | raise | raising
                                🙋‍♂️	People	man raising hand	gesture | hand | here | know | man | me | pick | question | raise | raising
                                🙋‍♀️	People	woman raising hand	gesture | hand | here | know | me | pick | question | raise | raising | woman
                                🧏	People	deaf person	accessibility | deaf | ear | gesture | hear | person
                                🧏‍♂️	People	deaf man	accessibility | deaf | ear | gesture | hear | man
                                🧏‍♀️	People	deaf woman	accessibility | deaf | ear | gesture | hear | woman
                                🙇	People	person bowing	apology | ask | beg | bow | bowing | favor | forgive | gesture | meditate | meditation | person | pity | regret | sorry
                                🙇‍♂️	People	man bowing	apology | ask | beg | bow | bowing | favor | forgive | gesture | man | meditate | meditation | pity | regret | sorry
                                🙇‍♀️	People	woman bowing	apology | ask | beg | bow | bowing | favor | forgive | gesture | meditate | meditation | pity | regret | sorry | woman
                                🤦	People	person facepalming	again | bewilder | disbelief | exasperation | facepalm | no | not | oh | omg | person | shock | smh
                                🤦‍♂️	People	man facepalming	again | bewilder | disbelief | exasperation | facepalm | man | no | not | oh | omg | shock | smh
                                🤦‍♀️	People	woman facepalming	again | bewilder | disbelief | exasperation | facepalm | no | not | oh | omg | shock | smh | woman
                                🤷	People	person shrugging	doubt | dunno | guess | idk | ignorance | indifference | knows | maybe | person | shrug | shrugging | whatever | who
                                🤷‍♂️	People	man shrugging	doubt | dunno | guess | idk | ignorance | indifference | knows | man | maybe | shrug | shrugging | whatever | who
                                🤷‍♀️	People	woman shrugging	doubt | dunno | guess | idk | ignorance | indifference | knows | maybe | shrug | shrugging | whatever | who | woman
                                🧑‍⚕️	People	health worker	doctor | health | healthcare | nurse | therapist | worker
                                👨‍⚕️	People	man health worker	doctor | health | healthcare | man | nurse | therapist | worker
                                👩‍⚕️	People	woman health worker	doctor | health | healthcare | nurse | therapist | woman | worker
                                🧑‍🎓	People	student	graduate | student
                                👨‍🎓	People	man student	graduate | man | student
                                👩‍🎓	People	woman student	graduate | student | woman
                                🧑‍🏫	People	teacher	instructor | lecturer | professor | teacher
                                👨‍🏫	People	man teacher	instructor | lecturer | man | professor | teacher
                                👩‍🏫	People	woman teacher	instructor | lecturer | professor | teacher | woman
                                🧑‍⚖️	People	judge	judge | justice | law | scales
                                👨‍⚖️	People	man judge	judge | justice | law | man | scales
                                👩‍⚖️	People	woman judge	judge | justice | law | scales | woman
                                🧑‍🌾	People	farmer	farmer | gardener | rancher
                                👨‍🌾	People	man farmer	farmer | gardener | man | rancher
                                👩‍🌾	People	woman farmer	farmer | gardener | rancher | woman
                                🧑‍🍳	People	cook	chef | cook
                                👨‍🍳	People	man cook	chef | cook | man
                                👩‍🍳	People	woman cook	chef | cook | woman
                                🧑‍🔧	People	mechanic	electrician | mechanic | plumber | tradesperson
                                👨‍🔧	People	man mechanic	electrician | man | mechanic | plumber | tradesperson
                                👩‍🔧	People	woman mechanic	electrician | mechanic | plumber | tradesperson | woman
                                🧑‍🏭	People	factory worker	assembly | factory | industrial | worker
                                👨‍🏭	People	man factory worker	assembly | factory | industrial | man | worker
                                👩‍🏭	People	woman factory worker	assembly | factory | industrial | woman | worker
                                🧑‍💼	People	office worker	architect | business | manager | office | white-collar | worker
                                👨‍💼	People	man office worker	architect | business | man | manager | office | white-collar | worker
                                👩‍💼	People	woman office worker	architect | business | manager | office | white-collar | woman | worker
                                🧑‍🔬	People	scientist	biologist | chemist | engineer | mathematician | physicist | scientist
                                👨‍🔬	People	man scientist	biologist | chemist | engineer | man | mathematician | physicist | scientist
                                👩‍🔬	People	woman scientist	biologist | chemist | engineer | mathematician | physicist | scientist | woman
                                🧑‍💻	People	technologist	coder | computer | developer | inventor | software | technologist
                                👨‍💻	People	man technologist	coder | computer | developer | inventor | man | software | technologist
                                👩‍💻	People	woman technologist	coder | computer | developer | inventor | software | technologist | woman
                                🧑‍🎤	People	singer	actor | entertainer | rock | rockstar | singer | star
                                👨‍🎤	People	man singer	actor | entertainer | man | rock | rockstar | singer | star
                                👩‍🎤	People	woman singer	actor | entertainer | rock | rockstar | singer | star | woman
                                🧑‍🎨	People	artist	artist | palette
                                👨‍🎨	People	man artist	artist | man | palette
                                👩‍🎨	People	woman artist	artist | palette | woman
                                🧑‍✈️	People	pilot	pilot | plane
                                👨‍✈️	People	man pilot	man | pilot | plane
                                👩‍✈️	People	woman pilot	pilot | plane | woman
                                🧑‍🚀	People	astronaut	astronaut | rocket | space
                                👨‍🚀	People	man astronaut	astronaut | man | rocket | space
                                👩‍🚀	People	woman astronaut	astronaut | rocket | space | woman
                                🧑‍🚒	People	firefighter	fire | firefighter | firetruck
                                👨‍🚒	People	man firefighter	fire | firefighter | firetruck | man
                                👩‍🚒	People	woman firefighter	fire | firefighter | firetruck | woman
                                👮	People	police officer	apprehend | arrest | citation | cop | law | officer | over | police | pulled | undercover
                                👮‍♂️	People	man police officer	apprehend | arrest | citation | cop | law | man | officer | over | police | pulled | undercover
                                👮‍♀️	People	woman police officer	apprehend | arrest | citation | cop | law | officer | over | police | pulled | undercover | woman
                                🕵️	People	detective	detective | sleuth | spy
                                🕵️‍♂️	People	man detective	detective | man | sleuth | spy
                                🕵️‍♀️	People	woman detective	detective | sleuth | spy | woman
                                💂	People	guard	buckingham | guard | helmet | london | palace
                                💂‍♂️	People	man guard	buckingham | guard | helmet | london | man | palace
                                💂‍♀️	People	woman guard	buckingham | guard | helmet | london | palace | woman
                                🥷	People	ninja	assassin | fight | fighter | hidden | ninja | person | secret | skills | sly | soldier | stealth | war
                                👷	People	construction worker	build | construction | fix | hardhat | hat | man | person | rebuild | remodel | repair | work | worker
                                👷‍♂️	People	man construction worker	build | construction | fix | hardhat | hat | man | rebuild | remodel | repair | work | worker
                                👷‍♀️	People	woman construction worker	build | construction | fix | hardhat | hat | man | rebuild | remodel | repair | woman | work | worker
                                🫅	People	person with crown	crown | monarch | noble | person | regal | royal | royalty
                                🤴	People	prince	crown | fairy | fairytale | fantasy | king | prince | royal | royalty | tale
                                👸	People	princess	crown | fairy | fairytale | fantasy | princess | queen | royal | royalty | tale
                                👳	People	person wearing turban	person | turban | wearing
                                👳‍♂️	People	man wearing turban	man | turban | wearing
                                👳‍♀️	People	woman wearing turban	turban | wearing | woman
                                👲	People	person with skullcap	cap | Chinese | gua | guapi | hat | mao | person | pi | skullcap
                                🧕	People	woman with headscarf	bandana | head | headscarf | hijab | kerchief | mantilla | tichel | woman
                                🤵	People	person in tuxedo	formal | person | tuxedo | wedding
                                🤵‍♂️	People	man in tuxedo	formal | groom | man | tuxedo | wedding
                                🤵‍♀️	People	woman in tuxedo	formal | tuxedo | wedding | woman
                                👰	People	person with veil	person | veil | wedding
                                👰‍♂️	People	man with veil	man | veil | wedding
                                👰‍♀️	People	woman with veil	bride | veil | wedding | woman
                                🤰	People	pregnant woman	pregnant | woman
                                🫃	People	pregnant man	belly | bloated | full | man | overeat | pregnant
                                🫄	People	pregnant person	belly | bloated | full | overeat | person | pregnant | stuffed
                                🤱	People	breast-feeding	baby | breast | breast-feeding | feeding | mom | mother | nursing | woman
                                👩‍🍼	People	woman feeding baby	baby | feed | feeding | mom | mother | nanny | newborn | nursing | woman
                                👨‍🍼	People	man feeding baby	baby | dad | father | feed | feeding | man | nanny | newborn | nursing
                                🧑‍🍼	People	person feeding baby	baby | feed | feeding | nanny | newborn | nursing | parent
                                👼	People	baby angel	angel | baby | church | face | fairy | fairytale | fantasy | tale
                                🎅	People	Santa Claus	celebration | Christmas | claus | fairy | fantasy | father | holiday | merry | santa | tale | xmas
                                🤶	People	Mrs. Claus	celebration | Christmas | claus | fairy | fantasy | holiday | merry | mother | Mrs | santa | tale | xmas
                                🧑‍🎄	People	Mx Claus	celebration | Christmas | claus | fairy | fantasy | holiday | merry | Mx | santa | tale | xmas
                                🦸	People	superhero	good | hero | superhero | superpower
                                🦸‍♂️	People	man superhero	good | hero | man | superhero | superpower
                                🦸‍♀️	People	woman superhero	good | hero | heroine | superhero | superpower | woman
                                🦹	People	supervillain	bad | criminal | evil | superpower | supervillain | villain
                                🦹‍♂️	People	man supervillain	bad | criminal | evil | man | superpower | supervillain | villain
                                🦹‍♀️	People	woman supervillain	bad | criminal | evil | superpower | supervillain | villain | woman
                                🧙	People	mage	fantasy | mage | magic | play | sorcerer | sorceress | sorcery | spell | summon | witch | wizard
                                🧙‍♂️	People	man mage	fantasy | mage | magic | man | play | sorcerer | sorceress | sorcery | spell | summon | witch | wizard
                                🧙‍♀️	People	woman mage	fantasy | mage | magic | play | sorcerer | sorceress | sorcery | spell | summon | witch | wizard | woman
                                🧚	People	fairy	fairy | fairytale | fantasy | myth | person | pixie | tale | wings
                                🧚‍♂️	People	man fairy	fairy | fairytale | fantasy | man | myth | Oberon | person | pixie | Puck | tale | wings
                                🧚‍♀️	People	woman fairy	fairy | fairytale | fantasy | myth | person | pixie | tale | Titania | wings | woman
                                🧛	People	vampire	blood | Dracula | fangs | halloween | scary | supernatural | teeth | undead | vampire
                                🧛‍♂️	People	man vampire	blood | fangs | halloween | man | scary | supernatural | teeth | undead | vampire
                                🧛‍♀️	People	woman vampire	blood | fangs | halloween | scary | supernatural | teeth | undead | vampire | woman
                                🧜	People	merperson	creature | fairytale | folklore | merperson | ocean | sea | siren | trident
                                🧜‍♂️	People	merman	creature | fairytale | folklore | merman | Neptune | ocean | Poseidon | sea | siren | trident | Triton
                                🧜‍♀️	People	mermaid	creature | fairytale | folklore | mermaid | merwoman | ocean | sea | siren | trident
                                🧝	People	elf	elf | elves | enchantment | fantasy | folklore | magic | magical | myth
                                🧝‍♂️	People	man elf	elf | elves | enchantment | fantasy | folklore | magic | magical | man | myth
                                🧝‍♀️	People	woman elf	elf | elves | enchantment | fantasy | folklore | magic | magical | myth | woman
                                🧞	People	genie	djinn | fantasy | genie | jinn | lamp | myth | rub | wishes
                                🧞‍♂️	People	man genie	djinn | fantasy | genie | jinn | lamp | man | myth | rub | wishes
                                🧞‍♀️	People	woman genie	djinn | fantasy | genie | jinn | lamp | myth | rub | wishes | woman
                                🧟	People	zombie	apocalypse | dead | halloween | horror | scary | undead | walking | zombie
                                🧟‍♂️	People	man zombie	apocalypse | dead | halloween | horror | man | scary | undead | walking | zombie
                                🧟‍♀️	People	woman zombie	apocalypse | dead | halloween | horror | scary | undead | walking | woman | zombie
                                🧌	People	troll	fairy | fantasy | monster | tale | troll | trolling
                                🫈	People	hairy creature	bigfoot | cryptid | forest | giant | hairy | sasquatch | woodwose | yeti
                                💆	People	person getting massage	face | getting | headache | massage | person | relax | relaxing | salon | soothe | spa | tension | therapy | treatment
                                💆‍♂️	People	man getting massage	face | getting | headache | man | massage | relax | relaxing | salon | soothe | spa | tension | therapy | treatment
                                💆‍♀️	People	woman getting massage	face | getting | headache | massage | relax | relaxing | salon | soothe | spa | tension | therapy | treatment | woman
                                💇	People	person getting haircut	barber | beauty | chop | cosmetology | cut | groom | hair | haircut | parlor | person | shears | style
                                💇‍♂️	People	man getting haircut	barber | beauty | chop | cosmetology | cut | groom | hair | haircut | man | parlor | person | shears | style
                                💇‍♀️	People	woman getting haircut	barber | beauty | chop | cosmetology | cut | groom | hair | haircut | parlor | person | shears | style | woman
                                🚶	People	person walking	amble | gait | hike | man | pace | pedestrian | person | stride | stroll | walk | walking
                                🚶‍♂️	People	man walking	amble | gait | hike | man | pace | pedestrian | stride | stroll | walk | walking
                                🚶‍♀️	People	woman walking	amble | gait | hike | man | pace | pedestrian | stride | stroll | walk | walking | woman
                                🚶‍➡️	People	person walking: facing right	amble | facing | gait | hike | man | pace | pedestrian | person | right | stride | stroll | walk | walking
                                🚶‍♀️‍➡️	People	woman walking: facing right	amble | facing | gait | hike | man | pace | pedestrian | right | stride | stroll | walk | walking | woman
                                🚶‍♂️‍➡️	People	man walking: facing right	amble | facing | gait | hike | man | pace | pedestrian | right | stride | stroll | walk | walking
                                🧍	People	person standing	person | stand | standing
                                🧍‍♂️	People	man standing	man | stand | standing
                                🧍‍♀️	People	woman standing	stand | standing | woman
                                🧎	People	person kneeling	kneel | kneeling | knees | person
                                🧎‍♂️	People	man kneeling	kneel | kneeling | knees | man
                                🧎‍♀️	People	woman kneeling	kneel | kneeling | knees | woman
                                🧎‍➡️	People	person kneeling: facing right	facing | kneel | kneeling | knees | person | right
                                🧎‍♀️‍➡️	People	woman kneeling: facing right	facing | kneel | kneeling | knees | right | woman
                                🧎‍♂️‍➡️	People	man kneeling: facing right	facing | kneel | kneeling | knees | man | right
                                🧑‍🦯	People	person with white cane	accessibility | blind | cane | person | probing | white
                                🧑‍🦯‍➡️	People	person with white cane: facing right	accessibility | blind | cane | facing | person | probing | right | white
                                👨‍🦯	People	man with white cane	accessibility | blind | cane | man | probing | white
                                👨‍🦯‍➡️	People	man with white cane: facing right	accessibility | blind | cane | facing | man | probing | right | white
                                👩‍🦯	People	woman with white cane	accessibility | blind | cane | probing | white | woman
                                👩‍🦯‍➡️	People	woman with white cane: facing right	accessibility | blind | cane | facing | probing | right | white | woman
                                🧑‍🦼	People	person in motorized wheelchair	accessibility | motorized | person | wheelchair
                                🧑‍🦼‍➡️	People	person in motorized wheelchair: facing right	accessibility | facing | motorized | person | right | wheelchair
                                👨‍🦼	People	man in motorized wheelchair	accessibility | man | motorized | wheelchair
                                👨‍🦼‍➡️	People	man in motorized wheelchair: facing right	accessibility | facing | man | motorized | right | wheelchair
                                👩‍🦼	People	woman in motorized wheelchair	accessibility | motorized | wheelchair | woman
                                👩‍🦼‍➡️	People	woman in motorized wheelchair: facing right	accessibility | facing | motorized | right | wheelchair | woman
                                🧑‍🦽	People	person in manual wheelchair	accessibility | manual | person | wheelchair
                                🧑‍🦽‍➡️	People	person in manual wheelchair: facing right	accessibility | facing | manual | person | right | wheelchair
                                👨‍🦽	People	man in manual wheelchair	accessibility | man | manual | wheelchair
                                👨‍🦽‍➡️	People	man in manual wheelchair: facing right	accessibility | facing | man | manual | right | wheelchair
                                👩‍🦽	People	woman in manual wheelchair	accessibility | manual | wheelchair | woman
                                👩‍🦽‍➡️	People	woman in manual wheelchair: facing right	accessibility | facing | manual | right | wheelchair | woman
                                🏃	People	person running	fast | hurry | marathon | move | person | quick | race | racing | run | rush | speed
                                🏃‍♂️	People	man running	fast | hurry | man | marathon | move | quick | race | racing | run | rush | speed
                                🏃‍♀️	People	woman running	fast | hurry | marathon | move | quick | race | racing | run | rush | speed | woman
                                🏃‍➡️	People	person running: facing right	facing | fast | hurry | marathon | move | person | quick | race | racing | right | run | rush | speed
                                🏃‍♀️‍➡️	People	woman running: facing right	facing | fast | hurry | marathon | move | quick | race | racing | right | run | rush | speed | woman
                                🏃‍♂️‍➡️	People	man running: facing right	facing | fast | hurry | man | marathon | move | quick | race | racing | right | run | rush | speed
                                🧑‍🩰	People	ballet dancer	ballet | dancer
                                💃	People	woman dancing	dance | dancer | dancing | elegant | festive | flair | flamenco | groove | let’s | salsa | tango | woman
                                🕺	People	man dancing	dance | dancer | dancing | elegant | festive | flair | flamenco | groove | let’s | man | salsa | tango
                                🕴️	People	person in suit levitating	business | levitating | person | suit
                                👯	People	people with bunny ears	bestie | bff | bunny | counterpart | dancer | double | ear | identical | pair | party | partying | people | soulmate | twin | twinsies
                                👯‍♂️	People	men with bunny ears	bestie | bff | bunny | counterpart | dancer | double | ear | identical | men | pair | party | partying | people | soulmate | twin | twinsies
                                👯‍♀️	People	women with bunny ears	bestie | bff | bunny | counterpart | dancer | double | ear | identical | pair | party | partying | people | soulmate | twin | twinsies | women
                                🧖	People	person in steamy room	day | luxurious | pamper | person | relax | room | sauna | spa | steam | steambath | unwind
                                🧖‍♂️	People	man in steamy room	day | luxurious | man | pamper | relax | room | sauna | spa | steam | steambath | unwind
                                🧖‍♀️	People	woman in steamy room	day | luxurious | pamper | relax | room | sauna | spa | steam | steambath | unwind | woman
                                🧗	People	person climbing	climb | climber | climbing | mountain | person | rock | scale | up
                                🧗‍♂️	People	man climbing	climb | climber | climbing | man | mountain | rock | scale | up
                                🧗‍♀️	People	woman climbing	climb | climber | climbing | mountain | rock | scale | up | woman
                                🤺	People	person fencing	fencer | fencing | person | sword
                                🏇	People	horse racing	horse | jockey | racehorse | racing | riding | sport
                                ⛷️	People	skier	ski | skier | snow
                                🏂	People	snowboarder	ski | snow | snowboard | snowboarder | sport
                                🏌️	People	person golfing	ball | birdie | caddy | driving | golf | golfing | green | person | pga | putt | range | tee
                                🏌️‍♂️	People	man golfing	ball | birdie | caddy | driving | golf | golfing | green | man | pga | putt | range | tee
                                🏌️‍♀️	People	woman golfing	ball | birdie | caddy | driving | golf | golfing | green | pga | putt | range | tee | woman
                                🏄	People	person surfing	beach | ocean | person | sport | surf | surfer | surfing | swell | waves
                                🏄‍♂️	People	man surfing	beach | man | ocean | sport | surf | surfer | surfing | swell | waves
                                🏄‍♀️	People	woman surfing	beach | ocean | person | sport | surf | surfer | surfing | swell | waves
                                🚣	People	person rowing boat	boat | canoe | cruise | fishing | lake | oar | paddle | person | raft | river | row | rowboat | rowing
                                🚣‍♂️	People	man rowing boat	boat | canoe | cruise | fishing | lake | man | oar | paddle | raft | river | row | rowboat | rowing
                                🚣‍♀️	People	woman rowing boat	boat | canoe | cruise | fishing | lake | oar | paddle | raft | river | row | rowboat | rowing | woman
                                🏊	People	person swimming	freestyle | person | sport | swim | swimmer | swimming | triathlon
                                🏊‍♂️	People	man swimming	freestyle | man | sport | swim | swimmer | swimming | triathlon
                                🏊‍♀️	People	woman swimming	freestyle | man | sport | swim | swimmer | swimming | triathlon
                                ⛹️	People	person bouncing ball	athletic | ball | basketball | bouncing | championship | dribble | net | person | player | throw
                                ⛹️‍♂️	People	man bouncing ball	athletic | ball | basketball | bouncing | championship | dribble | man | net | player | throw
                                ⛹️‍♀️	People	woman bouncing ball	athletic | ball | basketball | bouncing | championship | dribble | net | player | throw | woman
                                🏋️	People	person lifting weights	barbell | bodybuilder | deadlift | lifter | lifting | person | powerlifting | weight | weightlifter | weights | workout
                                🏋️‍♂️	People	man lifting weights	barbell | bodybuilder | deadlift | lifter | lifting | man | powerlifting | weight | weightlifter | weights | workout
                                🏋️‍♀️	People	woman lifting weights	barbell | bodybuilder | deadlift | lifter | lifting | powerlifting | weight | weightlifter | weights | woman | workout
                                🚴	People	person biking	bicycle | bicyclist | bike | biking | cycle | cyclist | person | riding | sport
                                🚴‍♂️	People	man biking	bicycle | bicyclist | bike | biking | cycle | cyclist | man | riding | sport
                                🚴‍♀️	People	woman biking	bicycle | bicyclist | bike | biking | cycle | cyclist | riding | sport | woman
                                🚵	People	person mountain biking	bicycle | bicyclist | bike | biking | cycle | cyclist | mountain | person | riding | sport
                                🚵‍♂️	People	man mountain biking	bicycle | bicyclist | bike | biking | cycle | cyclist | man | mountain | riding | sport
                                🚵‍♀️	People	woman mountain biking	bicycle | bicyclist | bike | biking | cycle | cyclist | mountain | riding | sport | woman
                                🤸	People	person cartwheeling	active | cartwheel | cartwheeling | excited | flip | gymnastics | happy | person | somersault
                                🤸‍♂️	People	man cartwheeling	active | cartwheel | cartwheeling | excited | flip | gymnastics | happy | man | somersault
                                🤸‍♀️	People	woman cartwheeling	active | cartwheel | cartwheeling | excited | flip | gymnastics | happy | somersault | woman
                                🤼	People	people wrestling	combat | duel | grapple | people | ring | tournament | wrestle | wrestling
                                🤼‍♂️	People	men wrestling	combat | duel | grapple | men | ring | tournament | wrestle | wrestling
                                🤼‍♀️	People	women wrestling	combat | duel | grapple | ring | tournament | women | wrestle | wrestling
                                🤽	People	person playing water polo	person | playing | polo | sport | swimming | water | waterpolo
                                🤽‍♂️	People	man playing water polo	man | playing | polo | sport | swimming | water | waterpolo
                                🤽‍♀️	People	woman playing water polo	playing | polo | sport | swimming | water | waterpolo | woman
                                🤾	People	person playing handball	athletics | ball | catch | chuck | handball | hurl | lob | person | pitch | playing | sport | throw | toss
                                🤾‍♂️	People	man playing handball	athletics | ball | catch | chuck | handball | hurl | lob | man | pitch | playing | sport | throw | toss
                                🤾‍♀️	People	woman playing handball	athletics | ball | catch | chuck | handball | hurl | lob | pitch | playing | sport | throw | toss | woman
                                🤹	People	person juggling	act | balance | balancing | handle | juggle | juggling | manage | multitask | person | skill
                                🤹‍♂️	People	man juggling	act | balance | balancing | handle | juggle | juggling | man | manage | multitask | skill
                                🤹‍♀️	People	woman juggling	act | balance | balancing | handle | juggle | juggling | manage | multitask | skill | woman
                                🧘	People	person in lotus position	cross | legged | legs | lotus | meditation | peace | person | position | relax | serenity | yoga | yogi | zen
                                🧘‍♂️	People	man in lotus position	cross | legged | legs | lotus | man | meditation | peace | position | relax | serenity | yoga | yogi | zen
                                🧘‍♀️	People	woman in lotus position	cross | legged | legs | lotus | meditation | peace | position | relax | serenity | woman | yoga | yogi | zen
                                🛀	People	person taking bath	bath | bathtub | person | taking | tub
                                🛌	People	person in bed	bed | bedtime | good | goodnight | hotel | nap | night | person | sleep | tired | zzz
                                🧑‍🤝‍🧑	People	people holding hands	bae | bestie | bff | couple | dating | flirt | friends | hand | hold | people | twins
                                👭	People	women holding hands	bae | bestie | bff | couple | dating | flirt | friends | girls | hand | hold | sisters | twins | women
                                👫	People	woman and man holding hands	bae | bestie | bff | couple | dating | flirt | friends | hand | hold | man | twins | woman
                                👬	People	men holding hands	bae | bestie | bff | boys | brothers | couple | dating | flirt | friends | hand | hold | men | twins
                                💏	People	kiss	anniversary | babe | bae | couple | date | dating | heart | kiss | love | mwah | person | romance | together | xoxo
                                👩‍❤️‍💋‍👨	People	kiss: woman, man	anniversary | babe | bae | couple | date | dating | heart | kiss | love | man | mwah | person | romance | together | woman | xoxo
                                👨‍❤️‍💋‍👨	People	kiss: man, man	anniversary | babe | bae | couple | date | dating | heart | kiss | love | man | mwah | person | romance | together | xoxo
                                👩‍❤️‍💋‍👩	People	kiss: woman, woman	anniversary | babe | bae | couple | date | dating | heart | kiss | love | mwah | person | romance | together | woman | xoxo
                                💑	People	couple with heart	anniversary | babe | bae | couple | dating | heart | kiss | love | person | relationship | romance | together | you
                                👩‍❤️‍👨	People	couple with heart: woman, man	anniversary | babe | bae | couple | dating | heart | kiss | love | man | person | relationship | romance | together | woman | you
                                👨‍❤️‍👨	People	couple with heart: man, man	anniversary | babe | bae | couple | dating | heart | kiss | love | man | person | relationship | romance | together | you
                                👩‍❤️‍👩	People	couple with heart: woman, woman	anniversary | babe | bae | couple | dating | heart | kiss | love | person | relationship | romance | together | woman | you
                                👨‍👩‍👦	People	family: man, woman, boy	boy | child | family | man | woman
                                👨‍👩‍👧	People	family: man, woman, girl	child | family | girl | man | woman
                                👨‍👩‍👧‍👦	People	family: man, woman, girl, boy	boy | child | family | girl | man | woman
                                👨‍👩‍👦‍👦	People	family: man, woman, boy, boy	boy | child | family | man | woman
                                👨‍👩‍👧‍👧	People	family: man, woman, girl, girl	child | family | girl | man | woman
                                👨‍👨‍👦	People	family: man, man, boy	boy | child | family | man
                                👨‍👨‍👧	People	family: man, man, girl	child | family | girl | man
                                👨‍👨‍👧‍👦	People	family: man, man, girl, boy	boy | child | family | girl | man
                                👨‍👨‍👦‍👦	People	family: man, man, boy, boy	boy | child | family | man
                                👨‍👨‍👧‍👧	People	family: man, man, girl, girl	child | family | girl | man
                                👩‍👩‍👦	People	family: woman, woman, boy	boy | child | family | woman
                                👩‍👩‍👧	People	family: woman, woman, girl	child | family | girl | woman
                                👩‍👩‍👧‍👦	People	family: woman, woman, girl, boy	boy | child | family | girl | woman
                                👩‍👩‍👦‍👦	People	family: woman, woman, boy, boy	boy | child | family | woman
                                👩‍👩‍👧‍👧	People	family: woman, woman, girl, girl	child | family | girl | woman
                                👨‍👦	People	family: man, boy	boy | child | family | man
                                👨‍👦‍👦	People	family: man, boy, boy	boy | child | family | man
                                👨‍👧	People	family: man, girl	child | family | girl | man
                                👨‍👧‍👦	People	family: man, girl, boy	boy | child | family | girl | man
                                👨‍👧‍👧	People	family: man, girl, girl	child | family | girl | man
                                👩‍👦	People	family: woman, boy	boy | child | family | woman
                                👩‍👦‍👦	People	family: woman, boy, boy	boy | child | family | woman
                                👩‍👧	People	family: woman, girl	child | family | girl | woman
                                👩‍👧‍👦	People	family: woman, girl, boy	boy | child | family | girl | woman
                                👩‍👧‍👧	People	family: woman, girl, girl	child | family | girl | woman
                                🗣️	People	speaking head	face | head | silhouette | speak | speaking
                                👤	People	bust in silhouette	bust | mysterious | shadow | silhouette
                                👥	People	busts in silhouette	bff | bust | busts | everyone | friend | friends | people | silhouette
                                🫂	People	people hugging	comfort | embrace | farewell | friendship | goodbye | hello | hug | hugging | love | people | thanks
                                👪	People	family	child | family
                                🧑‍🧑‍🧒	People	family: adult, adult, child	adult | child | family
                                🧑‍🧑‍🧒‍🧒	People	family: adult, adult, child, child	adult | child | family
                                🧑‍🧒	People	family: adult, child	adult | child | family
                                🧑‍🧒‍🧒	People	family: adult, child, child	adult | child | family
                                👣	People	footprints	barefoot | clothing | footprint | footprints | omw | print | walk
                                🫆	People	fingerprint	clue | crime | detective | fingerprint | forensics | identity | mystery | print | safety | trace
                                🐵	Animals	monkey face	animal | banana | face | monkey
                                🐒	Animals	monkey	animal | banana | monkey
                                🦍	Animals	gorilla	animal | gorilla
                                🦧	Animals	orangutan	animal | ape | monkey | orangutan
                                🐶	Animals	dog face	adorbs | animal | dog | face | pet | puppies | puppy
                                🐕	Animals	dog	animal | animals | dog | dogs | pet
                                🦮	Animals	guide dog	accessibility | animal | blind | dog | guide
                                🐕‍🦺	Animals	service dog	accessibility | animal | assistance | dog | service
                                🐩	Animals	poodle	animal | dog | fluffy | poodle
                                🐺	Animals	wolf	animal | face | wolf
                                🦊	Animals	fox	animal | face | fox
                                🦝	Animals	raccoon	animal | curious | raccoon | sly
                                🐱	Animals	cat face	animal | cat | face | kitten | kitty | pet
                                🐈	Animals	cat	animal | animals | cat | cats | kitten | pet
                                🐈‍⬛	Animals	black cat	animal | black | cat | feline | halloween | meow | unlucky
                                🦁	Animals	lion	alpha | animal | face | Leo | lion | mane | order | rawr | roar | safari | strong | zodiac
                                🐯	Animals	tiger face	animal | big | cat | face | predator | tiger
                                🐅	Animals	tiger	animal | big | cat | predator | tiger | zoo
                                🐆	Animals	leopard	animal | big | cat | leopard | predator | zoo
                                🐴	Animals	horse face	animal | dressage | equine | face | farm | horse | horses
                                🫎	Animals	moose	alces | animal | antlers | elk | mammal | moose
                                🫏	Animals	donkey	animal | ass | burro | donkey | hinny | mammal | mule | stubborn
                                🐎	Animals	horse	animal | equestrian | farm | horse | racehorse | racing
                                🦄	Animals	unicorn	face | unicorn
                                🦓	Animals	zebra	animal | stripe | zebra
                                🦌	Animals	deer	animal | deer
                                🦬	Animals	bison	animal | bison | buffalo | herd | wisent
                                🐮	Animals	cow face	animal | cow | face | farm | milk | moo
                                🐂	Animals	ox	animal | animals | bull | farm | ox | Taurus | zodiac
                                🐃	Animals	water buffalo	animal | buffalo | water | zoo
                                🐄	Animals	cow	animal | animals | cow | farm | milk | moo
                                🐷	Animals	pig face	animal | bacon | face | farm | pig | pork
                                🐖	Animals	pig	animal | bacon | farm | pig | pork | sow
                                🐗	Animals	boar	animal | boar | pig
                                🐽	Animals	pig nose	animal | face | farm | nose | pig | smell | snout
                                🐏	Animals	ram	animal | Aries | horns | male | ram | sheep | zodiac | zoo
                                🐑	Animals	ewe	animal | baa | ewe | farm | female | fluffy | lamb | sheep | wool
                                🐐	Animals	goat	animal | Capricorn | farm | goat | milk | zodiac
                                🐪	Animals	camel	animal | camel | desert | dromedary | hump | one
                                🐫	Animals	two-hump camel	animal | bactrian | camel | desert | hump | two | two-hump
                                🦙	Animals	llama	alpaca | animal | guanaco | llama | vicuña | wool
                                🦒	Animals	giraffe	animal | giraffe | spots
                                🐘	Animals	elephant	animal | elephant
                                🦣	Animals	mammoth	animal | extinction | large | mammoth | tusk | wooly
                                🦏	Animals	rhinoceros	animal | rhinoceros
                                🦛	Animals	hippopotamus	animal | hippo | hippopotamus
                                🐭	Animals	mouse face	animal | face | mouse
                                🐁	Animals	mouse	animal | animals | mouse
                                🐀	Animals	rat	animal | rat
                                🐹	Animals	hamster	animal | face | hamster | pet
                                🐰	Animals	rabbit face	animal | bunny | face | pet | rabbit
                                🐇	Animals	rabbit	animal | bunny | pet | rabbit
                                🐿️	Animals	chipmunk	animal | chipmunk | squirrel
                                🦫	Animals	beaver	animal | beaver | dam | teeth
                                🦔	Animals	hedgehog	animal | hedgehog | spiny
                                🦇	Animals	bat	animal | bat | vampire
                                🐻	Animals	bear	animal | bear | face | grizzly | growl | honey
                                🐻‍❄️	Animals	polar bear	animal | arctic | bear | polar | white
                                🐨	Animals	koala	animal | australia | bear | down | face | koala | marsupial | under
                                🐼	Animals	panda	animal | bamboo | face | panda
                                🦥	Animals	sloth	lazy | sloth | slow
                                🦦	Animals	otter	animal | fishing | otter | playful
                                🦨	Animals	skunk	animal | skunk | stink
                                🦘	Animals	kangaroo	animal | joey | jump | kangaroo | marsupial
                                🦡	Animals	badger	animal | badger | honey | pester
                                🐾	Animals	paw prints	feet | paw | paws | print | prints
                                🦃	Animals	turkey	bird | gobble | thanksgiving | turkey
                                🐔	Animals	chicken	animal | bird | chicken | ornithology
                                🐓	Animals	rooster	animal | bird | ornithology | rooster
                                🐣	Animals	hatching chick	animal | baby | bird | chick | egg | hatching
                                🐤	Animals	baby chick	animal | baby | bird | chick | ornithology
                                🐥	Animals	front-facing baby chick	animal | baby | bird | chick | front-facing | newborn | ornithology
                                🐦	Animals	bird	animal | bird | ornithology
                                🐧	Animals	penguin	animal | antarctica | bird | ornithology | penguin
                                🕊️	Animals	dove	bird | dove | fly | ornithology | peace
                                🦅	Animals	eagle	animal | bird | eagle | ornithology
                                🦆	Animals	duck	animal | bird | duck | ornithology
                                🦢	Animals	swan	animal | bird | cygnet | duckling | ornithology | swan | ugly
                                🦉	Animals	owl	animal | bird | ornithology | owl | wise
                                🦤	Animals	dodo	animal | bird | dodo | extinction | large | ornithology
                                🪶	Animals	feather	bird | feather | flight | light | plumage
                                🦩	Animals	flamingo	animal | bird | flamboyant | flamingo | ornithology | tropical
                                🦚	Animals	peacock	animal | bird | colorful | ornithology | ostentatious | peacock | peahen | pretty | proud
                                🦜	Animals	parrot	animal | bird | ornithology | parrot | pirate | talk
                                🪽	Animals	wing	angelic | ascend | aviation | bird | fly | flying | heavenly | mythology | soar | wing
                                🐦‍⬛	Animals	black bird	animal | beak | bird | black | caw | corvid | crow | ornithology | raven | rook
                                🪿	Animals	goose	animal | bird | duck | flock | fowl | gaggle | gander | geese | goose | honk | ornithology | silly
                                🐦‍🔥	Animals	phoenix	ascend | ascension | emerge | fantasy | firebird | glory | immortal | phoenix | rebirth | reincarnation | reinvent | renewal | revival | revive | rise | transform
                                🐸	Animals	frog	animal | face | frog
                                🐊	Animals	crocodile	animal | crocodile | zoo
                                🐢	Animals	turtle	animal | terrapin | tortoise | turtle
                                🦎	Animals	lizard	animal | lizard | reptile
                                🐍	Animals	snake	animal | bearer | Ophiuchus | serpent | snake | zodiac
                                🐲	Animals	dragon face	animal | dragon | face | fairy | fairytale | tale
                                🐉	Animals	dragon	animal | dragon | fairy | fairytale | knights | tale
                                🦕	Animals	sauropod	brachiosaurus | brontosaurus | dinosaur | diplodocus | sauropod
                                🦖	Animals	T-Rex	dinosaur | Rex | T | T-Rex | Tyrannosaurus
                                🐳	Animals	spouting whale	animal | beach | face | ocean | spouting | whale
                                🐋	Animals	whale	animal | beach | ocean | whale
                                🐬	Animals	dolphin	animal | beach | dolphin | flipper | ocean
                                🫍	Animals	orca	marine | ocean | whale
                                🦭	Animals	seal	animal | lion | ocean | sea | seal
                                🐟	Animals	fish	animal | dinner | fish | fishes | fishing | Pisces | zodiac
                                🐠	Animals	tropical fish	animal | fish | fishes | tropical
                                🐡	Animals	blowfish	animal | blowfish | fish
                                🦈	Animals	shark	animal | fish | shark
                                🐙	Animals	octopus	animal | creature | ocean | octopus
                                🐚	Animals	spiral shell	animal | beach | conch | sea | shell | spiral
                                🪸	Animals	coral	change | climate | coral | ocean | reef | sea
                                🪼	Animals	jellyfish	animal | aquarium | burn | invertebrate | jelly | jellyfish | life | marine | ocean | ouch | plankton | sea | sting | stinger | tentacles
                                🦀	Animals	crab	Cancer | crab | zodiac
                                🦞	Animals	lobster	animal | bisque | claws | lobster | seafood
                                🦐	Animals	shrimp	food | shellfish | shrimp | small
                                🦑	Animals	squid	animal | food | mollusk | squid
                                🦪	Animals	oyster	diving | oyster | pearl
                                🐌	Animals	snail	animal | escargot | garden | nature | slug | snail
                                🦋	Animals	butterfly	butterfly | insect | pretty
                                🐛	Animals	bug	animal | bug | garden | insect
                                🐜	Animals	ant	animal | ant | garden | insect
                                🐝	Animals	honeybee	animal | bee | bumblebee | honey | honeybee | insect | nature | spring
                                🪲	Animals	beetle	animal | beetle | bug | insect
                                🐞	Animals	lady beetle	animal | beetle | garden | insect | lady | ladybird | ladybug | nature
                                🦗	Animals	cricket	animal | bug | cricket | grasshopper | insect | Orthoptera
                                🪳	Animals	cockroach	animal | cockroach | insect | pest | roach
                                🕷️	Animals	spider	animal | insect | spider
                                🕸️	Animals	spider web	spider | web
                                🦂	Animals	scorpion	Scorpio | scorpion | Scorpius | zodiac
                                🦟	Animals	mosquito	bite | disease | fever | insect | malaria | mosquito | pest | virus
                                🪰	Animals	fly	animal | disease | fly | insect | maggot | pest | rotting
                                🪱	Animals	worm	animal | annelid | earthworm | parasite | worm
                                🦠	Animals	microbe	amoeba | bacteria | microbe | science | virus
                                💐	Animals	bouquet	anniversary | birthday | bouquet | date | flower | love | plant | romance
                                🌸	Animals	cherry blossom	blossom | cherry | flower | plant | spring | springtime
                                💮	Animals	white flower	flower | white
                                🪷	Animals	lotus	beauty | Buddhism | calm | flower | Hinduism | lotus | peace | purity | serenity
                                🏵️	Animals	rosette	plant | rosette
                                🌹	Animals	rose	beauty | elegant | flower | love | plant | red | rose | valentine
                                🥀	Animals	wilted flower	dying | flower | wilted
                                🌺	Animals	hibiscus	flower | hibiscus | plant
                                🌻	Animals	sunflower	flower | outdoors | plant | sun | sunflower
                                🌼	Animals	blossom	blossom | buttercup | dandelion | flower | plant
                                🌷	Animals	tulip	blossom | flower | growth | plant | tulip
                                🪻	Animals	hyacinth	bloom | bluebonnet | flower | hyacinth | indigo | lavender | lilac | lupine | plant | purple | shrub | snapdragon | spring | violet
                                🌱	Animals	seedling	plant | sapling | seedling | sprout | young
                                🪴	Animals	potted plant	decor | grow | house | nurturing | plant | pot | potted
                                🌲	Animals	evergreen tree	christmas | evergreen | forest | pine | tree
                                🌳	Animals	deciduous tree	deciduous | forest | green | habitat | shedding | tree
                                🌴	Animals	palm tree	beach | palm | plant | tree | tropical
                                🌵	Animals	cactus	cactus | desert | drought | nature | plant
                                🌾	Animals	sheaf of rice	ear | grain | grains | plant | rice | sheaf
                                🌿	Animals	herb	herb | leaf | plant
                                ☘️	Animals	shamrock	irish | plant | shamrock
                                🍀	Animals	four leaf clover	4 | clover | four | four-leaf | irish | leaf | lucky | plant
                                🍁	Animals	maple leaf	falling | leaf | maple
                                🍂	Animals	fallen leaf	autumn | fall | fallen | falling | leaf
                                🍃	Animals	leaf fluttering in wind	blow | flutter | fluttering | leaf | wind
                                🪹	Animals	empty nest	branch | empty | home | nest | nesting
                                🪺	Animals	nest with eggs	bird | branch | egg | eggs | nest | nesting
                                🍄	Animals	mushroom	fungus | mushroom | toadstool
                                🪾	Animals	leafless tree	bare | barren | branches | dead | drought | leafless | tree | trunk | winter | wood
                                🍇	Food	grapes	Dionysus | fruit | grape | grapes
                                🍈	Food	melon	cantaloupe | fruit | melon
                                🍉	Food	watermelon	fruit | watermelon
                                🍊	Food	tangerine	c | citrus | fruit | nectarine | orange | tangerine | vitamin
                                🍋	Food	lemon	citrus | fruit | lemon | sour
                                🍋‍🟩	Food	lime	acidity | citrus | cocktail | fruit | garnish | key | lime | margarita | mojito | refreshing | salsa | sour | tangy | tequila | tropical | zest
                                🍌	Food	banana	banana | fruit | potassium
                                🍍	Food	pineapple	colada | fruit | pina | pineapple | tropical
                                🥭	Food	mango	food | fruit | mango | tropical
                                🍎	Food	red apple	apple | diet | food | fruit | health | red | ripe
                                🍏	Food	green apple	apple | fruit | green
                                🍐	Food	pear	fruit | pear
                                🍑	Food	peach	fruit | peach
                                🍒	Food	cherries	berries | cherries | cherry | fruit | red
                                🍓	Food	strawberry	berry | fruit | strawberry
                                🫐	Food	blueberries	berries | berry | bilberry | blue | blueberries | blueberry | food | fruit
                                🥝	Food	kiwi fruit	food | fruit | kiwi
                                🍅	Food	tomato	food | fruit | tomato | vegetable
                                🫒	Food	olive	food | olive
                                🥥	Food	coconut	coconut | colada | palm | piña
                                🥑	Food	avocado	avocado | food | fruit
                                🍆	Food	eggplant	aubergine | eggplant | vegetable
                                🥔	Food	potato	food | potato | vegetable
                                🥕	Food	carrot	carrot | food | vegetable
                                🌽	Food	ear of corn	corn | crops | ear | farm | maize | maze
                                🌶️	Food	hot pepper	hot | pepper
                                🫑	Food	bell pepper	bell | capsicum | food | pepper | vegetable
                                🥒	Food	cucumber	cucumber | food | pickle | vegetable
                                🥬	Food	leafy green	bok | burgers | cabbage | choy | green | kale | leafy | lettuce | salad
                                🥦	Food	broccoli	broccoli | cabbage | wild
                                🧄	Food	garlic	flavoring | garlic
                                🧅	Food	onion	flavoring | onion
                                🥜	Food	peanuts	food | nut | peanut | peanuts | vegetable
                                🫘	Food	beans	beans | food | kidney | legume | small
                                🌰	Food	chestnut	almond | chestnut | plant
                                🫚	Food	ginger root	beer | ginger | health | herb | natural | root | spice
                                🫛	Food	pea pod	beans | beanstalk | edamame | legume | pea | pod | soybean | vegetable | veggie
                                🍄‍🟫	Food	brown mushroom	food | fungi | fungus | mushroom | nature | pizza | portobello | shiitake | shroom | spore | sprout | toppings | truffle | vegetable | vegetarian | veggie
                                🫜	Food	root vegetable	beet | food | garden | radish | root | salad | turnip | vegetable | vegetarian
                                🍞	Food	bread	bread | carbs | food | grain | loaf | restaurant | toast | wheat
                                🥐	Food	croissant	bread | breakfast | crescent | croissant | food | french | roll
                                🥖	Food	baguette bread	baguette | bread | food | french
                                🫓	Food	flatbread	arepa | bread | flatbread | food | gordita | lavash | naan | pita
                                🥨	Food	pretzel	convoluted | pretzel | twisted
                                🥯	Food	bagel	bagel | bakery | bread | breakfast | schmear
                                🥞	Food	pancakes	breakfast | crêpe | food | hotcake | pancake | pancakes
                                🧇	Food	waffle	breakfast | indecisive | iron | waffle
                                🧀	Food	cheese wedge	cheese | wedge
                                🍖	Food	meat on bone	bone | meat
                                🍗	Food	poultry leg	bone | chicken | drumstick | hungry | leg | poultry | turkey
                                🥩	Food	cut of meat	chop | cut | lambchop | meat | porkchop | red | steak
                                🥓	Food	bacon	bacon | breakfast | food | meat
                                🍔	Food	hamburger	burger | eat | fast | food | hamburger | hungry
                                🍟	Food	french fries	fast | food | french | fries
                                🍕	Food	pizza	cheese | food | hungry | pepperoni | pizza | slice
                                🌭	Food	hot dog	dog | frankfurter | hot | hotdog | sausage
                                🥪	Food	sandwich	bread | sandwich
                                🌮	Food	taco	mexican | taco
                                🌯	Food	burrito	burrito | mexican | wrap
                                🫔	Food	tamale	food | mexican | pamonha | tamale | wrapped
                                🥙	Food	stuffed flatbread	falafel | flatbread | food | gyro | kebab | stuffed
                                🧆	Food	falafel	chickpea | falafel | meatball
                                🥚	Food	egg	breakfast | egg | food
                                🍳	Food	cooking	breakfast | cooking | easy | egg | fry | frying | over | pan | restaurant | side | sunny | up
                                🥘	Food	shallow pan of food	casserole | food | paella | pan | shallow
                                🍲	Food	pot of food	food | pot | soup | stew
                                🫕	Food	fondue	cheese | chocolate | fondue | food | melted | pot | ski
                                🥣	Food	bowl with spoon	bowl | breakfast | cereal | congee | oatmeal | porridge | spoon
                                🥗	Food	green salad	food | green | salad
                                🍿	Food	popcorn	corn | movie | pop | popcorn
                                🧈	Food	butter	butter | dairy
                                🧂	Food	salt	condiment | flavor | mad | salt | salty | shaker | taste | upset
                                🥫	Food	canned food	can | canned | food
                                🍱	Food	bento box	bento | box | food
                                🍘	Food	rice cracker	cracker | food | rice
                                🍙	Food	rice ball	ball | food | Japanese | rice
                                🍚	Food	cooked rice	cooked | food | rice
                                🍛	Food	curry rice	curry | food | rice
                                🍜	Food	steaming bowl	bowl | chopsticks | food | noodle | pho | ramen | soup | steaming
                                🍝	Food	spaghetti	food | meatballs | pasta | restaurant | spaghetti
                                🍠	Food	roasted sweet potato	food | potato | roasted | sweet
                                🍢	Food	oden	food | kebab | oden | restaurant | seafood | skewer | stick
                                🍣	Food	sushi	food | sushi
                                🍤	Food	fried shrimp	fried | prawn | shrimp | tempura
                                🍥	Food	fish cake with swirl	cake | fish | food | pastry | restaurant | swirl
                                🥮	Food	moon cake	autumn | cake | festival | moon | yuèbǐng
                                🍡	Food	dango	dango | dessert | Japanese | skewer | stick | sweet
                                🥟	Food	dumpling	dumpling | empanada | gyōza | jiaozi | pierogi | potsticker
                                🥠	Food	fortune cookie	cookie | fortune | prophecy
                                🥡	Food	takeout box	box | chopsticks | delivery | food | oyster | pail | takeout
                                🍦	Food	soft ice cream	cream | dessert | food | ice | icecream | restaurant | serve | soft | sweet
                                🍧	Food	shaved ice	dessert | ice | restaurant | shaved | sweet
                                🍨	Food	ice cream	cream | dessert | food | ice | restaurant | sweet
                                🍩	Food	doughnut	breakfast | dessert | donut | doughnut | food | sweet
                                🍪	Food	cookie	chip | chocolate | cookie | dessert | sweet
                                🎂	Food	birthday cake	bday | birthday | cake | celebration | dessert | happy | pastry | sweet
                                🍰	Food	shortcake	cake | dessert | pastry | shortcake | slice | sweet
                                🧁	Food	cupcake	bakery | cupcake | dessert | sprinkles | sugar | sweet | treat
                                🥧	Food	pie	apple | filling | fruit | meat | pastry | pie | pumpkin | slice
                                🍫	Food	chocolate bar	bar | candy | chocolate | dessert | halloween | sweet | tooth
                                🍬	Food	candy	candy | cavities | dessert | halloween | restaurant | sweet | tooth | wrapper
                                🍭	Food	lollipop	candy | dessert | food | lollipop | restaurant | sweet
                                🍮	Food	custard	custard | dessert | pudding | sweet
                                🍯	Food	honey pot	barrel | bear | food | honey | honeypot | jar | pot | sweet
                                🍼	Food	baby bottle	babies | baby | birth | born | bottle | drink | infant | milk | newborn
                                🥛	Food	glass of milk	drink | glass | milk
                                ☕	Food	hot beverage	beverage | cafe | caffeine | chai | coffee | drink | hot | morning | steaming | tea
                                🫖	Food	teapot	brew | drink | food | pot | tea | teapot
                                🍵	Food	teacup without handle	beverage | cup | drink | handle | oolong | tea | teacup
                                🍶	Food	sake	bar | beverage | bottle | cup | drink | restaurant | sake
                                🍾	Food	bottle with popping cork	bar | bottle | cork | drink | popping
                                🍷	Food	wine glass	alcohol | bar | beverage | booze | club | drink | drinking | drinks | glass | restaurant | wine
                                🍸	Food	cocktail glass	alcohol | bar | booze | club | cocktail | drink | drinking | drinks | glass | mad | martini | men
                                🍹	Food	tropical drink	alcohol | bar | booze | club | cocktail | drink | drinking | drinks | drunk | mai | party | tai | tropical | tropics
                                🍺	Food	beer mug	alcohol | ale | bar | beer | booze | drink | drinking | drinks | mug | octoberfest | oktoberfest | pint | stein | summer
                                🍻	Food	clinking beer mugs	alcohol | bar | beer | booze | bottoms | cheers | clink | clinking | drinking | drinks | mugs
                                🥂	Food	clinking glasses	celebrate | clink | clinking | drink | glass | glasses
                                🥃	Food	tumbler glass	glass | liquor | scotch | shot | tumbler | whiskey | whisky
                                🫗	Food	pouring liquid	accident | drink | empty | glass | liquid | oops | pour | pouring | spill | water
                                🥤	Food	cup with straw	cup | drink | juice | malt | soda | soft | straw | water
                                🧋	Food	bubble tea	boba | bubble | food | milk | pearl | tea
                                🧃	Food	beverage box	beverage | box | juice | straw | sweet
                                🧉	Food	mate	drink | mate
                                🧊	Food	ice	cold | cube | ice | iceberg
                                🥢	Food	chopsticks	chopsticks | hashi | jeotgarak | kuaizi
                                🍽️	Food	fork and knife with plate	cooking | dinner | eat | fork | knife | plate
                                🍴	Food	fork and knife	breakfast | breaky | cooking | cutlery | delicious | dinner | eat | feed | food | fork | hungry | knife | lunch | restaurant | yum | yummy
                                🥄	Food	spoon	eat | spoon | tableware
                                🔪	Food	kitchen knife	chef | cooking | hocho | kitchen | knife | tool | weapon
                                🫙	Food	jar	condiment | container | empty | jar | nothing | sauce | store
                                🏺	Food	amphora	amphora | Aquarius | cooking | drink | jug | tool | weapon | zodiac
                                🌍	Travel	globe showing Europe-Africa	Africa | earth | Europe | Europe-Africa | globe | showing | world
                                🌎	Travel	globe showing Americas	Americas | earth | globe | showing | world
                                🌏	Travel	globe showing Asia-Australia	Asia | Asia-Australia | Australia | earth | globe | showing | world
                                🌐	Travel	globe with meridians	earth | globe | internet | meridians | web | world | worldwide
                                🗺️	Travel	world map	map | world
                                🗾	Travel	map of Japan	Japan | map
                                🧭	Travel	compass	compass | direction | magnetic | navigation | orienteering
                                🏔️	Travel	snow-capped mountain	cold | mountain | snow | snow-capped
                                ⛰️	Travel	mountain	mountain
                                🛘	Travel	landslide	avalanche | danger | disaster | earthquake | mountain | mudslide | rocks
                                🌋	Travel	volcano	eruption | mountain | nature | volcano
                                🗻	Travel	mount fuji	fuji | mount | mountain | nature
                                🏕️	Travel	camping	camping
                                🏖️	Travel	beach with umbrella	beach | umbrella
                                🏜️	Travel	desert	desert
                                🏝️	Travel	desert island	desert | island
                                🏞️	Travel	national park	national | park
                                🏟️	Travel	stadium	stadium
                                🏛️	Travel	classical building	building | classical
                                🏗️	Travel	building construction	building | construction | crane
                                🧱	Travel	brick	brick | bricks | clay | mortar | wall
                                🪨	Travel	rock	boulder | heavy | rock | solid | stone | tough
                                🪵	Travel	wood	log | lumber | timber | wood
                                🛖	Travel	hut	home | house | hut | roundhouse | shelter | yurt
                                🏘️	Travel	houses	house | houses
                                🏚️	Travel	derelict house	derelict | home | house
                                🏠	Travel	house	building | country | heart | home | house | ranch | settle | simple | suburban | suburbia | where
                                🏡	Travel	house with garden	building | country | garden | heart | home | house | ranch | settle | simple | suburban | suburbia | where
                                🏢	Travel	office building	building | city | cubical | job | office
                                🏣	Travel	Japanese post office	building | Japanese | office | post
                                🏤	Travel	post office	building | European | office | post
                                🏥	Travel	hospital	building | doctor | hospital | medicine
                                🏦	Travel	bank	bank | building
                                🏨	Travel	hotel	building | hotel
                                🏩	Travel	love hotel	building | hotel | love
                                🏪	Travel	convenience store	24 | building | convenience | hours | store
                                🏫	Travel	school	building | school
                                🏬	Travel	department store	building | department | store
                                🏭	Travel	factory	building | factory
                                🏯	Travel	Japanese castle	building | castle | Japanese
                                🏰	Travel	castle	building | castle | European
                                💒	Travel	wedding	chapel | hitched | nuptials | romance | wedding
                                🗼	Travel	Tokyo tower	Tokyo | tower
                                🗽	Travel	Statue of Liberty	liberty | Liberty | new | ny | nyc | statue | Statue | york
                                ⛪	Travel	church	bless | chapel | Christian | church | cross | religion
                                🕌	Travel	mosque	islam | masjid | mosque | Muslim | religion
                                🛕	Travel	hindu temple	hindu | temple
                                🕍	Travel	synagogue	Jew | Jewish | judaism | religion | synagogue | temple
                                ⛩️	Travel	shinto shrine	religion | shinto | shrine
                                🕋	Travel	kaaba	hajj | islam | kaaba | Muslim | religion | umrah
                                ⛲	Travel	fountain	fountain
                                ⛺	Travel	tent	camping | tent
                                🌁	Travel	foggy	fog | foggy
                                🌃	Travel	night with stars	night | star | stars
                                🏙️	Travel	cityscape	city | cityscape
                                🌄	Travel	sunrise over mountains	morning | mountains | over | sun | sunrise
                                🌅	Travel	sunrise	morning | nature | sun | sunrise
                                🌆	Travel	cityscape at dusk	at | building | city | cityscape | dusk | evening | landscape | sun | sunset
                                🌇	Travel	sunset	building | dusk | sun | sunset
                                🌉	Travel	bridge at night	at | bridge | night
                                ♨️	Travel	hot springs	hot | hotsprings | springs | steaming
                                🎠	Travel	carousel horse	carousel | entertainment | horse
                                🛝	Travel	playground slide	amusement | park | play | playground | playing | slide | sliding | theme
                                🎡	Travel	ferris wheel	amusement | ferris | park | theme | wheel
                                🎢	Travel	roller coaster	amusement | coaster | park | roller | theme
                                💈	Travel	barber pole	barber | cut | fresh | haircut | pole | shave
                                🎪	Travel	circus tent	circus | tent
                                🚂	Travel	locomotive	caboose | engine | locomotive | railway | steam | train | trains | travel
                                🚃	Travel	railway car	car | electric | railway | train | tram | travel | trolleybus
                                🚄	Travel	high-speed train	high-speed | railway | shinkansen | speed | train
                                🚅	Travel	bullet train	bullet | high-speed | nose | railway | shinkansen | speed | train | travel
                                🚆	Travel	train	arrived | choo | railway | train
                                🚇	Travel	metro	metro | subway | travel
                                🚈	Travel	light rail	arrived | light | monorail | rail | railway
                                🚉	Travel	station	railway | station | train
                                🚊	Travel	tram	tram | trolleybus
                                🚝	Travel	monorail	monorail | vehicle
                                🚞	Travel	mountain railway	car | mountain | railway | trip
                                🚋	Travel	tram car	bus | car | tram | trolley | trolleybus
                                🚌	Travel	bus	bus | school | vehicle
                                🚍	Travel	oncoming bus	bus | cars | oncoming
                                🚎	Travel	trolleybus	bus | tram | trolley | trolleybus
                                🚐	Travel	minibus	bus | drive | minibus | van | vehicle
                                🚑	Travel	ambulance	ambulance | emergency | vehicle
                                🚒	Travel	fire engine	engine | fire | truck
                                🚓	Travel	police car	5–0 | car | cops | patrol | police
                                🚔	Travel	oncoming police car	car | oncoming | police
                                🚕	Travel	taxi	cab | cabbie | car | drive | taxi | vehicle | yellow
                                🚖	Travel	oncoming taxi	cab | cabbie | cars | drove | hail | oncoming | taxi | yellow
                                🚗	Travel	automobile	automobile | car | driving | vehicle
                                🚘	Travel	oncoming automobile	automobile | car | cars | drove | oncoming | vehicle
                                🚙	Travel	sport utility vehicle	car | drive | recreational | sport | sportutility | utility | vehicle
                                🛻	Travel	pickup truck	automobile | car | flatbed | pick-up | pickup | transportation | truck
                                🚚	Travel	delivery truck	car | delivery | drive | truck | vehicle
                                🚛	Travel	articulated lorry	articulated | car | drive | lorry | move | semi | truck | vehicle
                                🚜	Travel	tractor	tractor | vehicle
                                🏎️	Travel	racing car	car | racing | zoom
                                🏍️	Travel	motorcycle	motorcycle | racing
                                🛵	Travel	motor scooter	motor | scooter
                                🦽	Travel	manual wheelchair	accessibility | manual | wheelchair
                                🦼	Travel	motorized wheelchair	accessibility | motorized | wheelchair
                                🛺	Travel	auto rickshaw	auto | rickshaw | tuk
                                🚲	Travel	bicycle	bicycle | bike | class | cycle | cycling | cyclist | gang | ride | spin | spinning
                                🛴	Travel	kick scooter	kick | scooter
                                🛹	Travel	skateboard	board | skate | skateboard | skater | wheels
                                🛼	Travel	roller skate	blades | roller | skate | skates | sport
                                🚏	Travel	bus stop	bus | busstop | stop
                                🛣️	Travel	motorway	highway | motorway | road
                                🛤️	Travel	railway track	railway | track | train
                                🛢️	Travel	oil drum	drum | oil
                                ⛽	Travel	fuel pump	diesel | fuel | fuelpump | gas | gasoline | pump | station
                                🛞	Travel	wheel	car | circle | tire | turn | vehicle | wheel
                                🚨	Travel	police car light	alarm | alert | beacon | car | emergency | light | police | revolving | siren
                                🚥	Travel	horizontal traffic light	horizontal | intersection | light | signal | stop | stoplight | traffic
                                🚦	Travel	vertical traffic light	drove | intersection | light | signal | stop | stoplight | traffic | vertical
                                🛑	Travel	stop sign	octagonal | sign | stop
                                🚧	Travel	construction	barrier | construction
                                ⚓	Travel	anchor	anchor | ship | tool
                                🛟	Travel	ring buoy	buoy | float | life | lifesaver | preserver | rescue | ring | safety | save | saver | swim
                                ⛵	Travel	sailboat	boat | resort | sailboat | sailing | sea | yacht
                                🛶	Travel	canoe	boat | canoe
                                🚤	Travel	speedboat	billionaire | boat | lake | luxury | millionaire | speedboat | summer | travel
                                🛳️	Travel	passenger ship	passenger | ship
                                ⛴️	Travel	ferry	boat | ferry | passenger
                                🛥️	Travel	motor boat	boat | motor | motorboat
                                🚢	Travel	ship	boat | passenger | ship | travel
                                ✈️	Travel	airplane	aeroplane | airplane | fly | flying | jet | plane | travel
                                🛩️	Travel	small airplane	aeroplane | airplane | plane | small
                                🛫	Travel	airplane departure	aeroplane | airplane | check-in | departure | departures | plane
                                🛬	Travel	airplane arrival	aeroplane | airplane | arrival | arrivals | arriving | landing | plane
                                🪂	Travel	parachute	hang-glide | parachute | parasail | skydive
                                💺	Travel	seat	chair | seat
                                🚁	Travel	helicopter	copter | helicopter | roflcopter | travel | vehicle
                                🚟	Travel	suspension railway	railway | suspension
                                🚠	Travel	mountain cableway	cable | cableway | gondola | lift | mountain | ski
                                🚡	Travel	aerial tramway	aerial | cable | car | gondola | ropeway | tramway
                                🛰️	Travel	satellite	satellite | space
                                🚀	Travel	rocket	launch | rocket | rockets | space | travel
                                🛸	Travel	flying saucer	aliens | extra | flying | saucer | terrestrial | UFO
                                🛎️	Travel	bellhop bell	bell | bellhop | hotel
                                🧳	Travel	luggage	bag | luggage | packing | roller | suitcase | travel
                                ⌛	Travel	hourglass done	done | hourglass | sand | time | timer
                                ⏳	Travel	hourglass not done	done | flowing | hourglass | hours | not | sand | timer | waiting | yolo
                                ⌚	Travel	watch	clock | time | watch
                                ⏰	Travel	alarm clock	alarm | clock | hours | hrs | late | time | waiting
                                ⏱️	Travel	stopwatch	clock | stopwatch | time
                                ⏲️	Travel	timer clock	clock | timer
                                🕰️	Travel	mantelpiece clock	clock | mantelpiece | time
                                🕛	Travel	twelve o’clock	12 | 12:00 | clock | o’clock | time | twelve
                                🕧	Travel	twelve-thirty	12 | 12:30 | 30 | clock | thirty | time | twelve | twelve-thirty
                                🕐	Travel	one o’clock	1 | 1:00 | clock | o’clock | one | time
                                🕜	Travel	one-thirty	1 | 1:30 | 30 | clock | one | one-thirty | thirty | time
                                🕑	Travel	two o’clock	2 | 2:00 | clock | o’clock | time | two
                                🕝	Travel	two-thirty	2 | 2:30 | 30 | clock | thirty | time | two | two-thirty
                                🕒	Travel	three o’clock	3 | 3:00 | clock | o’clock | three | time
                                🕞	Travel	three-thirty	3 | 3:30 | 30 | clock | thirty | three | three-thirty | time
                                🕓	Travel	four o’clock	4 | 4:00 | clock | four | o’clock | time
                                🕟	Travel	four-thirty	30 | 4 | 4:30 | clock | four | four-thirty | thirty | time
                                🕔	Travel	five o’clock	5 | 5:00 | clock | five | o’clock | time
                                🕠	Travel	five-thirty	30 | 5 | 5:30 | clock | five | five-thirty | thirty | time
                                🕕	Travel	six o’clock	6 | 6:00 | clock | o’clock | six | time
                                🕡	Travel	six-thirty	30 | 6 | 6:30 | clock | six | six-thirty | thirty
                                🕖	Travel	seven o’clock	0 | 7 | 7:00 | clock | o’clock | seven
                                🕢	Travel	seven-thirty	30 | 7 | 7:30 | clock | seven | seven-thirty | thirty
                                🕗	Travel	eight o’clock	8 | 8:00 | clock | eight | o’clock | time
                                🕣	Travel	eight-thirty	30 | 8 | 8:30 | clock | eight | eight-thirty | thirty | time
                                🕘	Travel	nine o’clock	9 | 9:00 | clock | nine | o’clock | time
                                🕤	Travel	nine-thirty	30 | 9 | 9:30 | clock | nine | nine-thirty | thirty | time
                                🕙	Travel	ten o’clock	0 | 10 | 10:00 | clock | o’clock | ten
                                🕥	Travel	ten-thirty	10 | 10:30 | 30 | clock | ten | ten-thirty | thirty | time
                                🕚	Travel	eleven o’clock	11 | 11:00 | clock | eleven | o’clock | time
                                🕦	Travel	eleven-thirty	11 | 11:30 | 30 | clock | eleven | eleven-thirty | thirty | time
                                🌑	Travel	new moon	dark | moon | new | space
                                🌒	Travel	waxing crescent moon	crescent | dreams | moon | space | waxing
                                🌓	Travel	first quarter moon	first | moon | quarter | space
                                🌔	Travel	waxing gibbous moon	gibbous | moon | space | waxing
                                🌕	Travel	full moon	full | moon | space
                                🌖	Travel	waning gibbous moon	gibbous | moon | space | waning
                                🌗	Travel	last quarter moon	last | moon | quarter | space
                                🌘	Travel	waning crescent moon	crescent | moon | space | waning
                                🌙	Travel	crescent moon	crescent | moon | ramadan | space
                                🌚	Travel	new moon face	face | moon | new | space
                                🌛	Travel	first quarter moon face	face | first | moon | quarter | space
                                🌜	Travel	last quarter moon face	dreams | face | last | moon | quarter
                                🌡️	Travel	thermometer	thermometer | weather
                                ☀️	Travel	sun	bright | rays | space | sun | sunny | weather
                                🌝	Travel	full moon face	bright | face | full | moon
                                🌞	Travel	sun with face	beach | bright | day | face | heat | shine | sun | sunny | sunshine | weather
                                🪐	Travel	ringed planet	planet | ringed | saturn | saturnine
                                ⭐	Travel	star	astronomy | medium | star | stars | white
                                🌟	Travel	glowing star	glittery | glow | glowing | night | shining | sparkle | star | win
                                🌠	Travel	shooting star	falling | night | shooting | space | star
                                🌌	Travel	milky way	milky | space | way
                                ☁️	Travel	cloud	cloud | weather
                                ⛅	Travel	sun behind cloud	behind | cloud | cloudy | sun | weather
                                ⛈️	Travel	cloud with lightning and rain	cloud | lightning | rain | thunder | thunderstorm
                                🌤️	Travel	sun behind small cloud	behind | cloud | sun | weather
                                🌥️	Travel	sun behind large cloud	behind | cloud | sun | weather
                                🌦️	Travel	sun behind rain cloud	behind | cloud | rain | sun | weather
                                🌧️	Travel	cloud with rain	cloud | rain | weather
                                🌨️	Travel	cloud with snow	cloud | cold | snow | weather
                                🌩️	Travel	cloud with lightning	cloud | lightning | weather
                                🌪️	Travel	tornado	cloud | tornado | weather | whirlwind
                                🌫️	Travel	fog	cloud | fog | weather
                                🌬️	Travel	wind face	blow | cloud | face | wind
                                🌀	Travel	cyclone	cyclone | dizzy | hurricane | twister | typhoon | weather
                                🌈	Travel	rainbow	gay | genderqueer | glbt | glbtq | lesbian | lgbt | lgbtq | lgbtqia | nature | pride | queer | rain | rainbow | trans | transgender | weather
                                🌂	Travel	closed umbrella	closed | clothing | rain | umbrella
                                ☂️	Travel	umbrella	clothing | rain | umbrella
                                ☔	Travel	umbrella with rain drops	clothing | drop | drops | rain | umbrella | weather
                                ⛱️	Travel	umbrella on ground	ground | rain | sun | umbrella
                                ⚡	Travel	high voltage	danger | electric | electricity | high | lightning | nature | thunder | thunderbolt | voltage | zap
                                ❄️	Travel	snowflake	cold | snow | snowflake | weather
                                ☃️	Travel	snowman	cold | man | snow | snowman
                                ⛄	Travel	snowman without snow	cold | man | snow | snowman
                                ☄️	Travel	comet	comet | space
                                🔥	Travel	fire	af | burn | fire | flame | hot | lit | litaf | tool
                                💧	Travel	droplet	cold | comic | drop | droplet | nature | sad | sweat | tear | water | weather
                                🌊	Travel	water wave	nature | ocean | surf | surfer | surfing | water | wave
                                🎃	Activities	jack-o-lantern	celebration | halloween | jack | jack-o-lantern | lantern | pumpkin
                                🎄	Activities	Christmas tree	celebration | Christmas | tree
                                🎆	Activities	fireworks	boom | celebration | entertainment | fireworks | yolo
                                🎇	Activities	sparkler	boom | celebration | fireworks | sparkle | sparkler
                                🧨	Activities	firecracker	dynamite | explosive | fire | firecracker | fireworks | light | pop | popping | spark
                                ✨	Activities	sparkles	* | magic | sparkle | sparkles | star
                                🎈	Activities	balloon	balloon | birthday | celebrate | celebration
                                🎉	Activities	party popper	awesome | birthday | celebrate | celebration | excited | hooray | party | popper | tada | woohoo
                                🎊	Activities	confetti ball	ball | celebrate | celebration | confetti | party | woohoo
                                🎋	Activities	tanabata tree	banner | celebration | Japanese | tanabata | tree
                                🎍	Activities	pine decoration	bamboo | celebration | decoration | Japanese | pine | plant
                                🎎	Activities	Japanese dolls	celebration | doll | dolls | festival | Japanese
                                🎏	Activities	carp streamer	carp | celebration | streamer
                                🎐	Activities	wind chime	bell | celebration | chime | wind
                                🎑	Activities	moon viewing ceremony	celebration | ceremony | moon | viewing
                                🧧	Activities	red envelope	envelope | gift | good | hóngbāo | lai | luck | money | red | see
                                🎀	Activities	ribbon	celebration | ribbon
                                🎁	Activities	wrapped gift	birthday | bow | box | celebration | christmas | gift | present | surprise | wrapped
                                🎗️	Activities	reminder ribbon	celebration | reminder | ribbon
                                🎟️	Activities	admission tickets	admission | ticket | tickets
                                🎫	Activities	ticket	admission | stub | ticket
                                🎖️	Activities	military medal	award | celebration | medal | military
                                🏆	Activities	trophy	champion | champs | prize | slay | sport | trophy | victory | win | winning
                                🏅	Activities	sports medal	award | gold | medal | sports | winner
                                🥇	Activities	1st place medal	1st | first | gold | medal | place
                                🥈	Activities	2nd place medal	2nd | medal | place | second | silver
                                🥉	Activities	3rd place medal	3rd | bronze | medal | place | third
                                ⚽	Activities	soccer ball	ball | football | futbol | soccer | sport
                                ⚾	Activities	baseball	ball | baseball | sport
                                🥎	Activities	softball	ball | glove | softball | sports | underarm
                                🏀	Activities	basketball	ball | basketball | hoop | sport
                                🏐	Activities	volleyball	ball | game | volleyball
                                🏈	Activities	american football	american | ball | bowl | football | sport | super
                                🏉	Activities	rugby football	ball | football | rugby | sport
                                🎾	Activities	tennis	ball | racquet | sport | tennis
                                🥏	Activities	flying disc	disc | flying | ultimate
                                🎳	Activities	bowling	ball | bowling | game | sport | strike
                                🏏	Activities	cricket game	ball | bat | cricket | game
                                🏑	Activities	field hockey	ball | field | game | hockey | stick
                                🏒	Activities	ice hockey	game | hockey | ice | puck | stick
                                🥍	Activities	lacrosse	ball | goal | lacrosse | sports | stick
                                🏓	Activities	ping pong	ball | bat | game | paddle | ping | pingpong | pong | table | tennis
                                🏸	Activities	badminton	badminton | birdie | game | racquet | shuttlecock
                                🥊	Activities	boxing glove	boxing | glove
                                🥋	Activities	martial arts uniform	arts | judo | karate | martial | taekwondo | uniform
                                🥅	Activities	goal net	goal | net
                                ⛳	Activities	flag in hole	flag | golf | hole | sport
                                ⛸️	Activities	ice skate	ice | skate | skating
                                🎣	Activities	fishing pole	entertainment | fish | fishing | pole | sport
                                🤿	Activities	diving mask	diving | mask | scuba | snorkeling
                                🎽	Activities	running shirt	athletics | running | sash | shirt
                                🎿	Activities	skis	ski | skis | snow | sport
                                🛷	Activities	sled	luge | sled | sledge | sleigh | snow | toboggan
                                🥌	Activities	curling stone	curling | game | rock | stone
                                🎯	Activities	bullseye	bull | bullseye | dart | direct | entertainment | game | hit | target
                                🪀	Activities	yo-yo	fluctuate | toy | yo-yo
                                🪁	Activities	kite	fly | kite | soar
                                🔫	Activities	water pistol	gun | handgun | pistol | revolver | tool | water | weapon
                                🎱	Activities	pool 8 ball	8 | 8ball | ball | billiard | eight | game | pool
                                🔮	Activities	crystal ball	ball | crystal | fairy | fairytale | fantasy | fortune | future | magic | tale | tool
                                🪄	Activities	magic wand	magic | magician | wand | witch | wizard
                                🎮	Activities	video game	controller | entertainment | game | gamepad | gaming | video
                                🕹️	Activities	joystick	game | joystick | video | videogame
                                🎰	Activities	slot machine	casino | gamble | gambling | game | machine | slot | slots
                                🎲	Activities	game die	dice | die | entertainment | game
                                🧩	Activities	puzzle piece	clue | interlocking | jigsaw | piece | puzzle
                                🧸	Activities	teddy bear	bear | plaything | plush | stuffed | teddy | toy
                                🪅	Activities	piñata	candy | celebrate | celebration | cinco | de | festive | mayo | party | pinada | pinata | piñata
                                🪩	Activities	mirror ball	ball | dance | disco | glitter | mirror | party
                                🪆	Activities	nesting dolls	babooshka | baboushka | babushka | doll | dolls | matryoshka | nesting | russia
                                ♠️	Activities	spade suit	card | game | spade | suit
                                ♥️	Activities	heart suit	card | emotion | game | heart | hearts | suit
                                ♦️	Activities	diamond suit	card | diamond | game | suit
                                ♣️	Activities	club suit	card | club | clubs | game | suit
                                ♟️	Activities	chess pawn	chess | dupe | expendable | pawn
                                🃏	Activities	joker	card | game | joker | wildcard
                                🀄	Activities	mahjong red dragon	dragon | game | mahjong | red
                                🎴	Activities	flower playing cards	card | cards | flower | game | Japanese | playing
                                🎭	Activities	performing arts	actor | actress | art | arts | entertainment | mask | performing | theater | theatre | thespian
                                🖼️	Activities	framed picture	art | frame | framed | museum | painting | picture
                                🎨	Activities	artist palette	art | artist | artsy | arty | colorful | creative | entertainment | museum | painter | painting | palette
                                🧵	Activities	thread	needle | sewing | spool | string | thread
                                🪡	Activities	sewing needle	embroidery | needle | sew | sewing | stitches | sutures | tailoring | thread
                                🧶	Activities	yarn	ball | crochet | knit | yarn
                                🪢	Activities	knot	cord | knot | rope | tangled | tie | twine | twist
                                👓	Objects	glasses	clothing | eye | eyeglasses | eyewear | glasses
                                🕶️	Objects	sunglasses	dark | eye | eyewear | glasses | sunglasses
                                🥽	Objects	goggles	dive | eye | goggles | protection | scuba | swimming | welding
                                🥼	Objects	lab coat	clothes | coat | doctor | dr | experiment | jacket | lab | scientist | white
                                🦺	Objects	safety vest	emergency | safety | vest
                                👔	Objects	necktie	clothing | employed | necktie | serious | shirt | tie
                                👕	Objects	t-shirt	blue | casual | clothes | clothing | collar | dressed | shirt | shopping | t-shirt | tshirt | weekend
                                👖	Objects	jeans	blue | casual | clothes | clothing | denim | dressed | jeans | pants | shopping | trousers | weekend
                                🧣	Objects	scarf	bundle | cold | neck | scarf | up
                                🧤	Objects	gloves	gloves | hand
                                🧥	Objects	coat	brr | bundle | coat | cold | jacket | up
                                🧦	Objects	socks	socks | stocking
                                👗	Objects	dress	clothes | clothing | dress | dressed | fancy | shopping
                                👘	Objects	kimono	clothing | comfortable | kimono
                                🥻	Objects	sari	clothing | dress | sari
                                🩱	Objects	one-piece swimsuit	bathing | one-piece | suit | swimsuit
                                🩲	Objects	briefs	bathing | briefs | one-piece | suit | swimsuit | underwear
                                🩳	Objects	shorts	bathing | pants | shorts | suit | swimsuit | underwear
                                👙	Objects	bikini	bathing | beach | bikini | clothing | pool | suit | swim
                                👚	Objects	woman’s clothes	blouse | clothes | clothing | collar | dress | dressed | lady | shirt | shopping | woman | woman’s
                                🪭	Objects	folding hand fan	clack | clap | cool | cooling | dance | fan | flirt | flutter | folding | hand | hot | shy
                                👛	Objects	purse	clothes | clothing | coin | dress | fancy | handbag | purse | shopping
                                👜	Objects	handbag	bag | clothes | clothing | dress | handbag | lady | purse | shopping
                                👝	Objects	clutch bag	bag | clothes | clothing | clutch | dress | handbag | pouch | purse
                                🛍️	Objects	shopping bags	bag | bags | hotel | shopping
                                🎒	Objects	backpack	backpack | backpacking | bag | bookbag | education | rucksack | satchel | school
                                🩴	Objects	thong sandal	beach | flip | flop | sandal | sandals | shoe | thong | thongs | zōri
                                👞	Objects	man’s shoe	brown | clothes | clothing | feet | foot | kick | man | man’s | shoe | shoes | shopping
                                👟	Objects	running shoe	athletic | clothes | clothing | fast | kick | running | shoe | shoes | shopping | sneaker | tennis
                                🥾	Objects	hiking boot	backpacking | boot | brown | camping | hiking | outdoors | shoe
                                🥿	Objects	flat shoe	ballet | comfy | flat | flats | shoe | slip-on | slipper
                                👠	Objects	high-heeled shoe	clothes | clothing | dress | fashion | heel | heels | high-heeled | shoe | shoes | shopping | stiletto | woman
                                👡	Objects	woman’s sandal	clothing | sandal | shoe | woman | woman’s
                                🩰	Objects	ballet shoes	ballet | dance | shoes
                                👢	Objects	woman’s boot	boot | clothes | clothing | dress | shoe | shoes | shopping | woman | woman’s
                                🪮	Objects	hair pick	Afro | comb | groom | hair | pick
                                👑	Objects	crown	clothing | crown | family | king | medieval | queen | royal | royalty | win
                                👒	Objects	woman’s hat	clothes | clothing | garden | hat | hats | party | woman | woman’s
                                🎩	Objects	top hat	clothes | clothing | fancy | formal | hat | magic | top | tophat
                                🎓	Objects	graduation cap	cap | celebration | clothing | education | graduation | hat | scholar
                                🧢	Objects	billed cap	baseball | bent | billed | cap | dad | hat
                                🪖	Objects	military helmet	army | helmet | military | soldier | war | warrior
                                ⛑️	Objects	rescue worker’s helmet	aid | cross | face | hat | helmet | rescue | worker’s
                                📿	Objects	prayer beads	beads | clothing | necklace | prayer | religion
                                💄	Objects	lipstick	cosmetics | date | lipstick | makeup
                                💍	Objects	ring	diamond | engaged | engagement | married | ring | romance | shiny | sparkling | wedding
                                💎	Objects	gem stone	diamond | engagement | gem | jewel | money | romance | stone | wedding
                                🔇	Objects	muted speaker	mute | muted | quiet | silent | sound | speaker
                                🔈	Objects	speaker low volume	low | soft | sound | speaker | volume
                                🔉	Objects	speaker medium volume	medium | sound | speaker | volume
                                🔊	Objects	speaker high volume	high | loud | music | sound | speaker | volume
                                📢	Objects	loudspeaker	address | communication | loud | loudspeaker | public | sound
                                📣	Objects	megaphone	cheering | megaphone | sound
                                📯	Objects	postal horn	horn | post | postal
                                🔔	Objects	bell	bell | break | church | sound
                                🔕	Objects	bell with slash	bell | forbidden | mute | no | not | prohibited | quiet | silent | slash | sound
                                🎼	Objects	musical score	music | musical | note | score
                                🎵	Objects	musical note	music | musical | note | sound
                                🎶	Objects	musical notes	music | musical | note | notes | sound
                                🎙️	Objects	studio microphone	mic | microphone | music | studio
                                🎚️	Objects	level slider	level | music | slider
                                🎛️	Objects	control knobs	control | knobs | music
                                🎤	Objects	microphone	karaoke | mic | microphone | music | sing | sound
                                🎧	Objects	headphone	earbud | headphone | sound
                                📻	Objects	radio	entertainment | radio | tbt | video
                                🎷	Objects	saxophone	instrument | music | sax | saxophone
                                🎺	Objects	trumpet	instrument | music | trumpet
                                🪊	Objects	trombone	brass | instrument | jazz | music | sad | slide
                                🪗	Objects	accordion	accordion | box | concertina | instrument | music | squeeze | squeezebox
                                🎸	Objects	guitar	guitar | instrument | music | strat
                                🎹	Objects	musical keyboard	instrument | keyboard | music | musical | piano
                                🎻	Objects	violin	instrument | music | violin
                                🪕	Objects	banjo	banjo | music | stringed
                                🥁	Objects	drum	drum | drumsticks | music
                                🪘	Objects	long drum	beat | conga | drum | instrument | long | rhythm
                                🪇	Objects	maracas	cha | dance | instrument | maracas | music | party | percussion | rattle | shake | shaker
                                🪈	Objects	flute	band | fife | flautist | flute | instrument | marching | music | orchestra | piccolo | pipe | recorder | woodwind
                                🪉	Objects	harp	cupid | harp | instrument | love | music | orchestra
                                📱	Objects	mobile phone	cell | communication | mobile | phone | telephone
                                📲	Objects	mobile phone with arrow	arrow | build | call | cell | communication | mobile | phone | receive | telephone
                                ☎️	Objects	telephone	phone | telephone
                                📞	Objects	telephone receiver	communication | phone | receiver | telephone | voip
                                📟	Objects	pager	communication | pager
                                📠	Objects	fax machine	communication | fax | machine
                                🔋	Objects	battery	battery
                                🪫	Objects	low battery	battery | drained | electronic | energy | low | power
                                🔌	Objects	electric plug	electric | electricity | plug
                                💻	Objects	laptop	computer | laptop | office | pc | personal
                                🖥️	Objects	desktop computer	computer | desktop | monitor
                                🖨️	Objects	printer	computer | printer
                                ⌨️	Objects	keyboard	computer | keyboard
                                🖱️	Objects	computer mouse	computer | mouse
                                🖲️	Objects	trackball	computer | trackball
                                💽	Objects	computer disk	computer | disk | minidisk | optical
                                💾	Objects	floppy disk	computer | disk | floppy
                                💿	Objects	optical disk	blu-ray | CD | computer | disk | dvd | optical
                                📀	Objects	dvd	Blu-ray | cd | computer | disk | DVD | optical
                                🧮	Objects	abacus	abacus | calculation | calculator
                                🎥	Objects	movie camera	bollywood | camera | cinema | film | hollywood | movie | record
                                🎞️	Objects	film frames	cinema | film | frames | movie
                                📽️	Objects	film projector	cinema | film | movie | projector | video
                                🎬	Objects	clapper board	action | board | clapper | movie
                                📺	Objects	television	television | tv | video
                                📷	Objects	camera	camera | photo | selfie | snap | tbt | trip | video
                                📸	Objects	camera with flash	camera | flash | video
                                📹	Objects	video camera	camcorder | camera | tbt | video
                                📼	Objects	videocassette	old | school | tape | vcr | vhs | video | videocassette
                                🔍	Objects	magnifying glass tilted left	glass | lab | left | left-pointing | magnifying | science | search | tilted | tool
                                🔎	Objects	magnifying glass tilted right	contact | glass | lab | magnifying | right | right-pointing | science | search | tilted | tool
                                🕯️	Objects	candle	candle | light
                                💡	Objects	light bulb	bulb | comic | electric | idea | light
                                🔦	Objects	flashlight	electric | flashlight | light | tool | torch
                                🏮	Objects	red paper lantern	bar | lantern | light | paper | red | restaurant
                                🪔	Objects	diya lamp	diya | lamp | light | oil
                                📔	Objects	notebook with decorative cover	book | cover | decorated | decorative | education | notebook | school | writing
                                📕	Objects	closed book	book | closed | education
                                📖	Objects	open book	book | education | fantasy | knowledge | library | novels | open | reading
                                📗	Objects	green book	book | education | fantasy | green | library | reading
                                📘	Objects	blue book	blue | book | education | fantasy | library | reading
                                📙	Objects	orange book	book | education | fantasy | library | orange | reading
                                📚	Objects	books	book | books | education | fantasy | knowledge | library | novels | reading | school | study
                                📓	Objects	notebook	notebook
                                📒	Objects	ledger	ledger | notebook
                                📃	Objects	page with curl	curl | document | page | paper
                                📜	Objects	scroll	paper | scroll
                                📄	Objects	page facing up	document | facing | page | paper | up
                                📰	Objects	newspaper	communication | news | newspaper | paper
                                🗞️	Objects	rolled-up newspaper	news | newspaper | paper | rolled | rolled-up
                                📑	Objects	bookmark tabs	bookmark | mark | marker | tabs
                                🔖	Objects	bookmark	bookmark | mark
                                🏷️	Objects	label	label | tag
                                🪙	Objects	coin	coin | dollar | euro | gold | metal | money | rich | silver | treasure
                                💰	Objects	money bag	bag | bank | bet | billion | cash | cost | dollar | gold | million | money | moneybag | paid | paying | pot | rich | win
                                🪎	Objects	treasure chest	gem | gold | jewels | loot | money | prize | silver | valuables | wealth
                                💴	Objects	yen banknote	bank | banknote | bill | currency | money | note | yen
                                💵	Objects	dollar banknote	bank | banknote | bill | currency | dollar | money | note
                                💶	Objects	euro banknote	100 | bank | banknote | bill | currency | euro | money | note | rich
                                💷	Objects	pound banknote	bank | banknote | bill | billion | cash | currency | money | note | pound | pounds
                                💸	Objects	money with wings	bank | banknote | bill | billion | cash | dollar | fly | million | money | note | pay | wings
                                💳	Objects	credit card	bank | card | cash | charge | credit | money | pay
                                🧾	Objects	receipt	accounting | bookkeeping | evidence | invoice | proof | receipt
                                💹	Objects	chart increasing with yen	bank | chart | currency | graph | growth | increasing | market | money | rise | trend | upward | yen
                                ✉️	Objects	envelope	e-mail | email | envelope | letter
                                📧	Objects	e-mail	e-mail | email | letter | mail
                                📨	Objects	incoming envelope	delivering | e-mail | email | envelope | incoming | letter | mail | receive | sent
                                📩	Objects	envelope with arrow	arrow | communication | down | e-mail | email | envelope | letter | mail | outgoing | send | sent
                                📤	Objects	outbox tray	box | email | letter | mail | outbox | sent | tray
                                📥	Objects	inbox tray	box | email | inbox | letter | mail | receive | tray | zero
                                📦	Objects	package	box | communication | delivery | package | parcel | shipping
                                📫	Objects	closed mailbox with raised flag	closed | communication | flag | mail | mailbox | postbox | raised
                                📪	Objects	closed mailbox with lowered flag	closed | flag | lowered | mail | mailbox | postbox
                                📬	Objects	open mailbox with raised flag	flag | mail | mailbox | open | postbox | raised
                                📭	Objects	open mailbox with lowered flag	flag | lowered | mail | mailbox | open | postbox
                                📮	Objects	postbox	mail | mailbox | postbox
                                🗳️	Objects	ballot box with ballot	ballot | box
                                ✏️	Objects	pencil	pencil
                                ✒️	Objects	black nib	black | nib | pen
                                🖋️	Objects	fountain pen	fountain | pen
                                🖊️	Objects	pen	ballpoint | pen
                                🖌️	Objects	paintbrush	paintbrush | painting
                                🖍️	Objects	crayon	crayon
                                📝	Objects	memo	communication | media | memo | notes | pencil
                                💼	Objects	briefcase	briefcase | office
                                📁	Objects	file folder	file | folder
                                📂	Objects	open file folder	file | folder | open
                                🗂️	Objects	card index dividers	card | dividers | index
                                📅	Objects	calendar	calendar | date
                                📆	Objects	tear-off calendar	calendar | tear-off
                                🗒️	Objects	spiral notepad	note | notepad | pad | spiral
                                🗓️	Objects	spiral calendar	calendar | pad | spiral
                                📇	Objects	card index	card | index | old | rolodex | school
                                📈	Objects	chart increasing	chart | data | graph | growth | increasing | right | trend | up | upward
                                📉	Objects	chart decreasing	chart | data | decreasing | down | downward | graph | negative | trend
                                📊	Objects	bar chart	bar | chart | data | graph
                                📋	Objects	clipboard	clipboard | do | list | notes
                                📌	Objects	pushpin	collage | pin | pushpin
                                📍	Objects	round pushpin	location | map | pin | pushpin | round
                                📎	Objects	paperclip	paperclip
                                🖇️	Objects	linked paperclips	link | linked | paperclip | paperclips
                                📏	Objects	straight ruler	angle | edge | math | ruler | straight | straightedge
                                📐	Objects	triangular ruler	angle | math | rule | ruler | set | slide | triangle | triangular
                                ✂️	Objects	scissors	cut | cutting | paper | scissors | tool
                                🗃️	Objects	card file box	box | card | file
                                🗄️	Objects	file cabinet	cabinet | file | filing | paper
                                🗑️	Objects	wastebasket	can | garbage | trash | waste | wastebasket
                                🔒	Objects	locked	closed | lock | locked | private
                                🔓	Objects	unlocked	cracked | lock | open | unlock | unlocked
                                🔏	Objects	locked with pen	ink | lock | locked | nib | pen | privacy
                                🔐	Objects	locked with key	bike | closed | key | lock | locked | secure
                                🔑	Objects	key	key | keys | lock | major | password | unlock
                                🗝️	Objects	old key	clue | key | lock | old
                                🔨	Objects	hammer	hammer | home | improvement | repairs | tool
                                🪓	Objects	axe	ax | axe | chop | hatchet | split | wood
                                ⛏️	Objects	pick	hammer | mining | pick | tool
                                ⚒️	Objects	hammer and pick	hammer | pick | tool
                                🛠️	Objects	hammer and wrench	hammer | spanner | tool | wrench
                                🗡️	Objects	dagger	dagger | knife | weapon
                                ⚔️	Objects	crossed swords	crossed | swords | weapon
                                💣	Objects	bomb	bomb | boom | comic | dangerous | explosion | hot
                                🪃	Objects	boomerang	boomerang | rebound | repercussion | weapon
                                🏹	Objects	bow and arrow	archer | archery | arrow | bow | Sagittarius | tool | weapon | zodiac
                                🛡️	Objects	shield	shield | weapon
                                🪚	Objects	carpentry saw	carpenter | carpentry | cut | lumber | saw | tool | trim
                                🔧	Objects	wrench	home | improvement | spanner | tool | wrench
                                🪛	Objects	screwdriver	flathead | handy | screw | screwdriver | tool
                                🔩	Objects	nut and bolt	bolt | home | improvement | nut | tool
                                ⚙️	Objects	gear	cog | cogwheel | gear | tool
                                🗜️	Objects	clamp	clamp | compress | tool | vice
                                ⚖️	Objects	balance scale	balance | justice | Libra | scale | scales | tool | weight | zodiac
                                🦯	Objects	white cane	accessibility | blind | cane | probing | white
                                🔗	Objects	link	link | links
                                ⛓️‍💥	Objects	broken chain	break | breaking | broken | chain | cuffs | freedom
                                ⛓️	Objects	chains	chain | chains
                                🪝	Objects	hook	catch | crook | curve | ensnare | hook | point | selling
                                🧰	Objects	toolbox	box | chest | mechanic | red | tool | toolbox
                                🧲	Objects	magnet	attraction | horseshoe | magnet | magnetic | negative | positive | shape | u
                                🪜	Objects	ladder	climb | ladder | rung | step
                                🪏	Objects	shovel	bury | dig | garden | hole | plant | scoop | shovel | snow | spade
                                ⚗️	Objects	alembic	alembic | chemistry | tool
                                🧪	Objects	test tube	chemist | chemistry | experiment | lab | science | test | tube
                                🧫	Objects	petri dish	bacteria | biologist | biology | culture | dish | lab | petri
                                🧬	Objects	dna	biologist | dna | evolution | gene | genetics | life
                                🔬	Objects	microscope	experiment | lab | microscope | science | tool
                                🔭	Objects	telescope	contact | extraterrestrial | science | telescope | tool
                                📡	Objects	satellite antenna	aliens | antenna | contact | dish | satellite | science
                                💉	Objects	syringe	doctor | flu | medicine | needle | shot | sick | syringe | tool | vaccination
                                🩸	Objects	drop of blood	bleed | blood | donation | drop | injury | medicine | menstruation
                                💊	Objects	pill	doctor | drugs | medicated | medicine | pill | pills | sick | vitamin
                                🩹	Objects	adhesive bandage	adhesive | bandage
                                🩼	Objects	crutch	aid | cane | crutch | disability | help | hurt | injured | mobility | stick
                                🩺	Objects	stethoscope	doctor | heart | medicine | stethoscope
                                🩻	Objects	x-ray	bones | doctor | medical | skeleton | skull | x-ray | xray
                                🚪	Objects	door	back | closet | door | front
                                🛗	Objects	elevator	accessibility | elevator | hoist | lift
                                🪞	Objects	mirror	makeup | mirror | reflection | reflector | speculum
                                🪟	Objects	window	air | frame | fresh | opening | transparent | view | window
                                🛏️	Objects	bed	bed | hotel | sleep
                                🛋️	Objects	couch and lamp	couch | hotel | lamp
                                🪑	Objects	chair	chair | seat | sit
                                🚽	Objects	toilet	bathroom | toilet
                                🪠	Objects	plunger	cup | force | plumber | plunger | poop | suction | toilet
                                🚿	Objects	shower	shower | water
                                🛁	Objects	bathtub	bath | bathtub
                                🪤	Objects	mouse trap	bait | cheese | lure | mouse | mousetrap | snare | trap
                                🪒	Objects	razor	razor | sharp | shave
                                🧴	Objects	lotion bottle	bottle | lotion | moisturizer | shampoo | sunscreen
                                🧷	Objects	safety pin	diaper | pin | punk | rock | safety
                                🧹	Objects	broom	broom | cleaning | sweeping | witch
                                🧺	Objects	basket	basket | farming | laundry | picnic
                                🧻	Objects	roll of paper	paper | roll | toilet | towels
                                🪣	Objects	bucket	bucket | cask | pail | vat
                                🧼	Objects	soap	bar | bathing | clean | cleaning | lather | soap | soapdish
                                🫧	Objects	bubbles	bubble | bubbles | burp | clean | floating | pearl | soap | underwater
                                🪥	Objects	toothbrush	bathroom | brush | clean | dental | hygiene | teeth | toiletry | toothbrush
                                🧽	Objects	sponge	absorbing | cleaning | porous | soak | sponge
                                🧯	Objects	fire extinguisher	extinguish | extinguisher | fire | quench
                                🛒	Objects	shopping cart	cart | shopping | trolley
                                🚬	Objects	cigarette	cigarette | smoking
                                ⚰️	Objects	coffin	coffin | dead | death | vampire
                                🪦	Objects	headstone	cemetery | dead | grave | graveyard | headstone | memorial | rip | tomb | tombstone
                                ⚱️	Objects	funeral urn	ashes | death | funeral | urn
                                🧿	Objects	nazar amulet	amulet | bead | blue | charm | evil-eye | nazar | talisman
                                🪬	Objects	hamsa	amulet | Fatima | fortune | guide | hamsa | hand | Mary | Miriam | palm | protect | protection
                                🗿	Objects	moai	face | moai | moyai | statue | stoneface | travel
                                🪧	Objects	placard	card | demonstration | notice | picket | placard | plaque | protest | sign
                                🪪	Objects	identification card	card | credentials | document | ID | identification | license | security
                                🏧	Symbols	ATM sign	ATM | automated | bank | cash | money | sign | teller
                                🚮	Symbols	litter in bin sign	bin | litter | litterbin | sign
                                🚰	Symbols	potable water	drinking | potable | water
                                ♿	Symbols	wheelchair symbol	access | handicap | symbol | wheelchair
                                🚹	Symbols	men’s room	bathroom | lavatory | man | men’s | restroom | room | toilet | WC
                                🚺	Symbols	women’s room	bathroom | lavatory | restroom | room | toilet | WC | woman | women’s
                                🚻	Symbols	restroom	bathroom | lavatory | restroom | toilet | WC
                                🚼	Symbols	baby symbol	baby | changing | symbol
                                🚾	Symbols	water closet	bathroom | closet | lavatory | restroom | toilet | water | WC
                                🛂	Symbols	passport control	control | passport
                                🛃	Symbols	customs	customs | packing
                                🛄	Symbols	baggage claim	arrived | baggage | bags | case | checked | claim | journey | packing | plane | ready | travel | trip
                                🛅	Symbols	left luggage	baggage | case | left | locker | luggage
                                ⚠️	Symbols	warning	caution | warning
                                🚸	Symbols	children crossing	child | children | crossing | pedestrian | traffic
                                ⛔	Symbols	no entry	do | entry | fail | forbidden | no | not | pass | prohibited | traffic
                                🚫	Symbols	prohibited	entry | forbidden | no | not | prohibited | smoke
                                🚳	Symbols	no bicycles	bicycle | bicycles | bike | forbidden | no | not | prohibited
                                🚭	Symbols	no smoking	forbidden | no | not | prohibited | smoke | smoking
                                🚯	Symbols	no littering	forbidden | litter | littering | no | not | prohibited
                                🚱	Symbols	non-potable water	dry | non-drinking | non-potable | prohibited | water
                                🚷	Symbols	no pedestrians	forbidden | no | not | pedestrian | pedestrians | prohibited
                                📵	Symbols	no mobile phones	cell | forbidden | mobile | no | not | phone | phones | prohibited | telephone
                                🔞	Symbols	no one under eighteen	18 | age | eighteen | forbidden | no | not | one | prohibited | restriction | underage
                                ☢️	Symbols	radioactive	radioactive | sign
                                ☣️	Symbols	biohazard	biohazard | sign
                                ⬆️	Symbols	up arrow	arrow | cardinal | direction | north | up
                                ↗️	Symbols	up-right arrow	arrow | direction | intercardinal | northeast | up-right
                                ➡️	Symbols	right arrow	arrow | cardinal | direction | east | right
                                ↘️	Symbols	down-right arrow	arrow | direction | down-right | intercardinal | southeast
                                ⬇️	Symbols	down arrow	arrow | cardinal | direction | down | south
                                ↙️	Symbols	down-left arrow	arrow | direction | down-left | intercardinal | southwest
                                ⬅️	Symbols	left arrow	arrow | cardinal | direction | left | west
                                ↖️	Symbols	up-left arrow	arrow | direction | intercardinal | northwest | up-left
                                ↕️	Symbols	up-down arrow	arrow | up-down
                                ↔️	Symbols	left-right arrow	arrow | left-right
                                ↩️	Symbols	right arrow curving left	arrow | curving | left | right
                                ↪️	Symbols	left arrow curving right	arrow | curving | left | right
                                ⤴️	Symbols	right arrow curving up	arrow | curving | right | up
                                ⤵️	Symbols	right arrow curving down	arrow | curving | down | right
                                🔃	Symbols	clockwise vertical arrows	arrow | arrows | clockwise | refresh | reload | vertical
                                🔄	Symbols	counterclockwise arrows button	again | anticlockwise | arrow | arrows | button | counterclockwise | deja | refresh | rewindershins | vu
                                🔙	Symbols	BACK arrow	arrow | BACK
                                🔚	Symbols	END arrow	arrow | END
                                🔛	Symbols	ON! arrow	arrow | mark | ON!
                                🔜	Symbols	SOON arrow	arrow | brb | omw | SOON
                                🔝	Symbols	TOP arrow	arrow | homie | TOP | up
                                🛐	Symbols	place of worship	place | pray | religion | worship
                                ⚛️	Symbols	atom symbol	atheist | atom | symbol
                                🕉️	Symbols	om	Hindu | om | religion
                                ✡️	Symbols	star of David	David | Jew | Jewish | judaism | religion | star
                                ☸️	Symbols	wheel of dharma	Buddhist | dharma | religion | wheel
                                ☯️	Symbols	yin yang	difficult | lives | religion | tao | taoist | total | yang | yin | yinyang
                                ✝️	Symbols	latin cross	christ | Christian | cross | latin | religion
                                ☦️	Symbols	orthodox cross	Christian | cross | orthodox | religion
                                ☪️	Symbols	star and crescent	crescent | islam | Muslim | ramadan | religion | star
                                ☮️	Symbols	peace symbol	healing | peace | peaceful | symbol
                                🕎	Symbols	menorah	candelabrum | candlestick | hanukkah | jewish | judaism | menorah | religion
                                🔯	Symbols	dotted six-pointed star	dotted | fortune | jewish | judaism | six-pointed | star
                                🪯	Symbols	khanda	Deg | Fateh | Khalsa | Khanda | religion | Sikh | Sikhism | Tegh
                                ♈	Symbols	Aries	Aries | horoscope | ram | zodiac
                                ♉	Symbols	Taurus	bull | horoscope | ox | Taurus | zodiac
                                ♊	Symbols	Gemini	Gemini | horoscope | twins | zodiac
                                ♋	Symbols	Cancer	Cancer | crab | horoscope | zodiac
                                ♌	Symbols	Leo	horoscope | Leo | lion | zodiac
                                ♍	Symbols	Virgo	horoscope | Virgo | zodiac
                                ♎	Symbols	Libra	balance | horoscope | justice | Libra | scales | zodiac
                                ♏	Symbols	Scorpio	horoscope | Scorpio | scorpion | Scorpius | zodiac
                                ♐	Symbols	Sagittarius	archer | horoscope | Sagittarius | zodiac
                                ♑	Symbols	Capricorn	Capricorn | goat | horoscope | zodiac
                                ♒	Symbols	Aquarius	Aquarius | bearer | horoscope | water | zodiac
                                ♓	Symbols	Pisces	fish | horoscope | Pisces | zodiac
                                ⛎	Symbols	Ophiuchus	bearer | Ophiuchus | serpent | snake | zodiac
                                🔀	Symbols	shuffle tracks button	arrow | button | crossed | shuffle | tracks
                                🔁	Symbols	repeat button	arrow | button | clockwise | repeat
                                🔂	Symbols	repeat single button	arrow | button | clockwise | once | repeat | single
                                ▶️	Symbols	play button	arrow | button | play | right | triangle
                                ⏩	Symbols	fast-forward button	arrow | button | double | fast | fast-forward | forward
                                ⏭️	Symbols	next track button	arrow | button | next | scene | track | triangle
                                ⏯️	Symbols	play or pause button	arrow | button | pause | play | right | triangle
                                ◀️	Symbols	reverse button	arrow | button | left | reverse | triangle
                                ⏪	Symbols	fast reverse button	arrow | button | double | fast | reverse | rewind
                                ⏮️	Symbols	last track button	arrow | button | last | previous | scene | track | triangle
                                🔼	Symbols	upwards button	arrow | button | red | up | upwards
                                ⏫	Symbols	fast up button	arrow | button | double | fast | up
                                🔽	Symbols	downwards button	arrow | button | down | downwards | red
                                ⏬	Symbols	fast down button	arrow | button | double | down | fast
                                ⏸️	Symbols	pause button	bar | button | double | pause | vertical
                                ⏹️	Symbols	stop button	button | square | stop
                                ⏺️	Symbols	record button	button | circle | record
                                ⏏️	Symbols	eject button	button | eject
                                🎦	Symbols	cinema	camera | cinema | film | movie
                                🔅	Symbols	dim button	brightness | button | dim | low
                                🔆	Symbols	bright button	bright | brightness | button | light
                                📶	Symbols	antenna bars	antenna | bar | bars | cell | communication | mobile | phone | signal | telephone
                                🛜	Symbols	wireless	broadband | computer | connectivity | hotspot | internet | network | router | smartphone | wi-fi | wifi | wireless | wlan
                                📳	Symbols	vibration mode	cell | communication | mobile | mode | phone | telephone | vibration
                                📴	Symbols	mobile phone off	cell | mobile | off | phone | telephone
                                ♀️	Symbols	female sign	female | sign | woman
                                ♂️	Symbols	male sign	male | man | sign
                                ⚧️	Symbols	transgender symbol	symbol | transgender
                                ✖️	Symbols	multiply	× | cancel | multiplication | multiply | sign | x
                                ➕	Symbols	plus	+ | plus
                                ➖	Symbols	minus	- | − | heavy | math | minus | sign
                                ➗	Symbols	divide	÷ | divide | division | heavy | math | sign
                                🟰	Symbols	heavy equals sign	answer | equal | equality | equals | heavy | math | sign
                                ♾️	Symbols	infinity	forever | infinity | unbounded | universal
                                ‼️	Symbols	double exclamation mark	! | !! | bangbang | double | exclamation | mark | punctuation
                                ⁉️	Symbols	exclamation question mark	! | !? | ? | exclamation | interrobang | mark | punctuation | question
                                ❓	Symbols	red question mark	? | mark | punctuation | question | red
                                ❔	Symbols	white question mark	? | mark | outlined | punctuation | question | white
                                ❕	Symbols	white exclamation mark	! | exclamation | mark | outlined | punctuation | white
                                ❗	Symbols	red exclamation mark	! | exclamation | mark | punctuation | red
                                〰️	Symbols	wavy dash	dash | punctuation | wavy
                                💱	Symbols	currency exchange	bank | currency | exchange | money
                                💲	Symbols	heavy dollar sign	billion | cash | charge | currency | dollar | heavy | million | money | pay | sign
                                ⚕️	Symbols	medical symbol	aesculapius | medical | medicine | staff | symbol
                                ♻️	Symbols	recycling symbol	recycle | recycling | symbol
                                ⚜️	Symbols	fleur-de-lis	fleur-de-lis | knights
                                🔱	Symbols	trident emblem	anchor | emblem | poseidon | ship | tool | trident
                                📛	Symbols	name badge	badge | name
                                🔰	Symbols	Japanese symbol for beginner	beginner | chevron | green | Japanese | leaf | symbol | tool | yellow
                                ⭕	Symbols	hollow red circle	circle | heavy | hollow | large | o | red
                                ✅	Symbols	check mark button	✓ | button | check | checked | checkmark | complete | completed | done | fixed | mark | tick
                                ☑️	Symbols	check box with check	✓ | ballot | box | check | checked | done | off | tick
                                ✔️	Symbols	check mark	✓ | check | checked | checkmark | done | heavy | mark | tick
                                ❌	Symbols	cross mark	× | cancel | cross | mark | multiplication | multiply | x
                                ❎	Symbols	cross mark button	× | button | cross | mark | multiplication | multiply | square | x
                                ➰	Symbols	curly loop	curl | curly | loop
                                ➿	Symbols	double curly loop	curl | curly | double | loop
                                〽️	Symbols	part alternation mark	alternation | mark | part
                                ✳️	Symbols	eight-spoked asterisk	* | asterisk | eight-spoked
                                ✴️	Symbols	eight-pointed star	* | eight-pointed | star
                                ❇️	Symbols	sparkle	* | sparkle
                                ©️	Symbols	copyright	C | copyright
                                ®️	Symbols	registered	R | registered
                                ™️	Symbols	trade mark	mark | TM | trade | trademark
                                🫟	Symbols	splatter	drip | holi | ink | liquid | mess | paint | spill | splatter | stain
                                #️⃣	Symbols	keycap: #	keycap
                                *️⃣	Symbols	keycap: *	keycap
                                0️⃣	Symbols	keycap: 0	0 | keycap | zero
                                1️⃣	Symbols	keycap: 1	1 | keycap | one
                                2️⃣	Symbols	keycap: 2	2 | keycap | two
                                3️⃣	Symbols	keycap: 3	3 | keycap | three
                                4️⃣	Symbols	keycap: 4	4 | four | keycap
                                5️⃣	Symbols	keycap: 5	5 | five | keycap
                                6️⃣	Symbols	keycap: 6	6 | keycap | six
                                7️⃣	Symbols	keycap: 7	7 | keycap | seven
                                8️⃣	Symbols	keycap: 8	8 | eight | keycap
                                9️⃣	Symbols	keycap: 9	9 | keycap | nine
                                🔟	Symbols	keycap: 10	keycap
                                🔠	Symbols	input latin uppercase	ABCD | input | latin | letters | uppercase
                                🔡	Symbols	input latin lowercase	abcd | input | latin | letters | lowercase
                                🔢	Symbols	input numbers	1234 | input | numbers
                                🔣	Symbols	input symbols	& | % | ♪ | 〒 | input | symbols
                                🔤	Symbols	input latin letters	abc | alphabet | input | latin | letters
                                🅰️	Symbols	A button (blood type)	blood | button | type
                                🆎	Symbols	AB button (blood type)	AB | blood | button | type
                                🅱️	Symbols	B button (blood type)	B | blood | button | type
                                🆑	Symbols	CL button	button | CL
                                🆒	Symbols	COOL button	button | COOL
                                🆓	Symbols	FREE button	button | FREE
                                ℹ️	Symbols	information	I | information
                                🆔	Symbols	ID button	button | ID | identity
                                Ⓜ️	Symbols	circled M	circle | circled | M
                                🆕	Symbols	NEW button	button | NEW
                                🆖	Symbols	NG button	button | NG
                                🅾️	Symbols	O button (blood type)	blood | button | O | type
                                🆗	Symbols	OK button	button | OK | okay
                                🅿️	Symbols	P button	button | P | parking
                                🆘	Symbols	SOS button	button | help | SOS
                                🆙	Symbols	UP! button	button | mark | UP | UP!
                                🆚	Symbols	VS button	button | versus | VS
                                🈁	Symbols	Japanese “here” button	button | here | Japanese | katakana
                                🈂️	Symbols	Japanese “service charge” button	button | charge | Japanese | katakana | service
                                🈷️	Symbols	Japanese “monthly amount” button	amount | button | ideograph | Japanese | monthly
                                🈶	Symbols	Japanese “not free of charge” button	button | charge | free | ideograph | Japanese | not
                                🈯	Symbols	Japanese “reserved” button	button | ideograph | Japanese | reserved
                                🉐	Symbols	Japanese “bargain” button	bargain | button | ideograph | Japanese
                                🈹	Symbols	Japanese “discount” button	button | discount | ideograph | Japanese
                                🈚	Symbols	Japanese “free of charge” button	button | charge | free | ideograph | Japanese
                                🈲	Symbols	Japanese “prohibited” button	button | ideograph | Japanese | prohibited
                                🉑	Symbols	Japanese “acceptable” button	acceptable | button | ideograph | Japanese
                                🈸	Symbols	Japanese “application” button	application | button | ideograph | Japanese
                                🈴	Symbols	Japanese “passing grade” button	button | grade | ideograph | Japanese | passing
                                🈳	Symbols	Japanese “vacancy” button	button | ideograph | Japanese | vacancy
                                ㊗️	Symbols	Japanese “congratulations” button	button | congratulations | ideograph | Japanese
                                ㊙️	Symbols	Japanese “secret” button	button | ideograph | Japanese | secret
                                🈺	Symbols	Japanese “open for business” button	business | button | ideograph | Japanese | open
                                🈵	Symbols	Japanese “no vacancy” button	button | ideograph | Japanese | no | vacancy
                                🔴	Symbols	red circle	circle | geometric | red
                                🟠	Symbols	orange circle	circle | orange
                                🟡	Symbols	yellow circle	circle | yellow
                                🟢	Symbols	green circle	circle | green
                                🔵	Symbols	blue circle	blue | circle | geometric
                                🟣	Symbols	purple circle	circle | purple
                                🟤	Symbols	brown circle	brown | circle
                                ⚫	Symbols	black circle	black | circle | geometric
                                ⚪	Symbols	white circle	circle | geometric | white
                                🟥	Symbols	red square	card | penalty | red | square
                                🟧	Symbols	orange square	orange | square
                                🟨	Symbols	yellow square	card | penalty | square | yellow
                                🟩	Symbols	green square	green | square
                                🟦	Symbols	blue square	blue | square
                                🟪	Symbols	purple square	purple | square
                                🟫	Symbols	brown square	brown | square
                                ⬛	Symbols	black large square	black | geometric | large | square
                                ⬜	Symbols	white large square	geometric | large | square | white
                                ◼️	Symbols	black medium square	black | geometric | medium | square
                                ◻️	Symbols	white medium square	geometric | medium | square | white
                                ◾	Symbols	black medium-small square	black | geometric | medium-small | square
                                ◽	Symbols	white medium-small square	geometric | medium-small | square | white
                                ▪️	Symbols	black small square	black | geometric | small | square
                                ▫️	Symbols	white small square	geometric | small | square | white
                                🔶	Symbols	large orange diamond	diamond | geometric | large | orange
                                🔷	Symbols	large blue diamond	blue | diamond | geometric | large
                                🔸	Symbols	small orange diamond	diamond | geometric | orange | small
                                🔹	Symbols	small blue diamond	blue | diamond | geometric | small
                                🔺	Symbols	red triangle pointed up	geometric | pointed | red | triangle | up
                                🔻	Symbols	red triangle pointed down	down | geometric | pointed | red | triangle
                                💠	Symbols	diamond with a dot	comic | diamond | dot | geometric
                                🔘	Symbols	radio button	button | geometric | radio
                                🔳	Symbols	white square button	button | geometric | outlined | square | white
                                🔲	Symbols	black square button	black | button | geometric | square
                                🏁	Flags	chequered flag	checkered | chequered | finish | flag | flags | game | race | racing | sport | win
                                🚩	Flags	triangular flag	construction | flag | golf | post | triangular
                                🎌	Flags	crossed flags	celebration | cross | crossed | flags | Japanese
                                🏴	Flags	black flag	black | flag | waving
                                🏳️	Flags	white flag	flag | waving | white
                                🏳️‍🌈	Flags	rainbow flag	bisexual | flag | gay | genderqueer | glbt | glbtq | lesbian | lgbt | lgbtq | lgbtqia | pride | queer | rainbow | trans | transgender
                                🏳️‍⚧️	Flags	transgender flag	blue | flag | light | pink | transgender | white
                                🏴‍☠️	Flags	pirate flag	flag | Jolly | pirate | plunder | Roger | treasure
                                🇦🇨	Flags	flag: Ascension Island	flag
                                🇦🇩	Flags	flag: Andorra	flag
                                🇦🇪	Flags	flag: United Arab Emirates	flag
                                🇦🇫	Flags	flag: Afghanistan	flag
                                🇦🇬	Flags	flag: Antigua & Barbuda	flag
                                🇦🇮	Flags	flag: Anguilla	flag
                                🇦🇱	Flags	flag: Albania	flag
                                🇦🇲	Flags	flag: Armenia	flag
                                🇦🇴	Flags	flag: Angola	flag
                                🇦🇶	Flags	flag: Antarctica	flag
                                🇦🇷	Flags	flag: Argentina	flag
                                🇦🇸	Flags	flag: American Samoa	flag
                                🇦🇹	Flags	flag: Austria	flag
                                🇦🇺	Flags	flag: Australia	flag
                                🇦🇼	Flags	flag: Aruba	flag
                                🇦🇽	Flags	flag: Åland Islands	flag
                                🇦🇿	Flags	flag: Azerbaijan	flag
                                🇧🇦	Flags	flag: Bosnia & Herzegovina	flag
                                🇧🇧	Flags	flag: Barbados	flag
                                🇧🇩	Flags	flag: Bangladesh	flag
                                🇧🇪	Flags	flag: Belgium	flag
                                🇧🇫	Flags	flag: Burkina Faso	flag
                                🇧🇬	Flags	flag: Bulgaria	flag
                                🇧🇭	Flags	flag: Bahrain	flag
                                🇧🇮	Flags	flag: Burundi	flag
                                🇧🇯	Flags	flag: Benin	flag
                                🇧🇱	Flags	flag: St. Barthélemy	flag
                                🇧🇲	Flags	flag: Bermuda	flag
                                🇧🇳	Flags	flag: Brunei	flag
                                🇧🇴	Flags	flag: Bolivia	flag
                                🇧🇶	Flags	flag: Caribbean Netherlands	flag
                                🇧🇷	Flags	flag: Brazil	flag
                                🇧🇸	Flags	flag: Bahamas	flag
                                🇧🇹	Flags	flag: Bhutan	flag
                                🇧🇻	Flags	flag: Bouvet Island	flag
                                🇧🇼	Flags	flag: Botswana	flag
                                🇧🇾	Flags	flag: Belarus	flag
                                🇧🇿	Flags	flag: Belize	flag
                                🇨🇦	Flags	flag: Canada	flag
                                🇨🇨	Flags	flag: Cocos (Keeling) Islands	flag
                                🇨🇩	Flags	flag: Congo - Kinshasa	flag
                                🇨🇫	Flags	flag: Central African Republic	flag
                                🇨🇬	Flags	flag: Congo - Brazzaville	flag
                                🇨🇭	Flags	flag: Switzerland	flag
                                🇨🇮	Flags	flag: Côte d’Ivoire	flag
                                🇨🇰	Flags	flag: Cook Islands	flag
                                🇨🇱	Flags	flag: Chile	flag
                                🇨🇲	Flags	flag: Cameroon	flag
                                🇨🇳	Flags	flag: China	flag
                                🇨🇴	Flags	flag: Colombia	flag
                                🇨🇵	Flags	flag: Clipperton Island	flag
                                🇨🇶	Flags	flag: Sark	flag
                                🇨🇷	Flags	flag: Costa Rica	flag
                                🇨🇺	Flags	flag: Cuba	flag
                                🇨🇻	Flags	flag: Cape Verde	flag
                                🇨🇼	Flags	flag: Curaçao	flag
                                🇨🇽	Flags	flag: Christmas Island	flag
                                🇨🇾	Flags	flag: Cyprus	flag
                                🇨🇿	Flags	flag: Czechia	flag
                                🇩🇪	Flags	flag: Germany	flag
                                🇩🇬	Flags	flag: Diego Garcia	flag
                                🇩🇯	Flags	flag: Djibouti	flag
                                🇩🇰	Flags	flag: Denmark	flag
                                🇩🇲	Flags	flag: Dominica	flag
                                🇩🇴	Flags	flag: Dominican Republic	flag
                                🇩🇿	Flags	flag: Algeria	flag
                                🇪🇦	Flags	flag: Ceuta & Melilla	flag
                                🇪🇨	Flags	flag: Ecuador	flag
                                🇪🇪	Flags	flag: Estonia	flag
                                🇪🇬	Flags	flag: Egypt	flag
                                🇪🇭	Flags	flag: Western Sahara	flag
                                🇪🇷	Flags	flag: Eritrea	flag
                                🇪🇸	Flags	flag: Spain	flag
                                🇪🇹	Flags	flag: Ethiopia	flag
                                🇪🇺	Flags	flag: European Union	flag
                                🇫🇮	Flags	flag: Finland	flag
                                🇫🇯	Flags	flag: Fiji	flag
                                🇫🇰	Flags	flag: Falkland Islands	flag
                                🇫🇲	Flags	flag: Micronesia	flag
                                🇫🇴	Flags	flag: Faroe Islands	flag
                                🇫🇷	Flags	flag: France	flag
                                🇬🇦	Flags	flag: Gabon	flag
                                🇬🇧	Flags	flag: United Kingdom	flag
                                🇬🇩	Flags	flag: Grenada	flag
                                🇬🇪	Flags	flag: Georgia	flag
                                🇬🇫	Flags	flag: French Guiana	flag
                                🇬🇬	Flags	flag: Guernsey	flag
                                🇬🇭	Flags	flag: Ghana	flag
                                🇬🇮	Flags	flag: Gibraltar	flag
                                🇬🇱	Flags	flag: Greenland	flag
                                🇬🇲	Flags	flag: Gambia	flag
                                🇬🇳	Flags	flag: Guinea	flag
                                🇬🇵	Flags	flag: Guadeloupe	flag
                                🇬🇶	Flags	flag: Equatorial Guinea	flag
                                🇬🇷	Flags	flag: Greece	flag
                                🇬🇸	Flags	flag: South Georgia & South Sandwich Islands	flag
                                🇬🇹	Flags	flag: Guatemala	flag
                                🇬🇺	Flags	flag: Guam	flag
                                🇬🇼	Flags	flag: Guinea-Bissau	flag
                                🇬🇾	Flags	flag: Guyana	flag
                                🇭🇰	Flags	flag: Hong Kong SAR China	flag
                                🇭🇲	Flags	flag: Heard & McDonald Islands	flag
                                🇭🇳	Flags	flag: Honduras	flag
                                🇭🇷	Flags	flag: Croatia	flag
                                🇭🇹	Flags	flag: Haiti	flag
                                🇭🇺	Flags	flag: Hungary	flag
                                🇮🇨	Flags	flag: Canary Islands	flag
                                🇮🇩	Flags	flag: Indonesia	flag
                                🇮🇪	Flags	flag: Ireland	flag
                                🇮🇱	Flags	flag: Israel	flag
                                🇮🇲	Flags	flag: Isle of Man	flag
                                🇮🇳	Flags	flag: India	flag
                                🇮🇴	Flags	flag: British Indian Ocean Territory	flag
                                🇮🇶	Flags	flag: Iraq	flag
                                🇮🇷	Flags	flag: Iran	flag
                                🇮🇸	Flags	flag: Iceland	flag
                                🇮🇹	Flags	flag: Italy	flag
                                🇯🇪	Flags	flag: Jersey	flag
                                🇯🇲	Flags	flag: Jamaica	flag
                                🇯🇴	Flags	flag: Jordan	flag
                                🇯🇵	Flags	flag: Japan	flag
                                🇰🇪	Flags	flag: Kenya	flag
                                🇰🇬	Flags	flag: Kyrgyzstan	flag
                                🇰🇭	Flags	flag: Cambodia	flag
                                🇰🇮	Flags	flag: Kiribati	flag
                                🇰🇲	Flags	flag: Comoros	flag
                                🇰🇳	Flags	flag: St. Kitts & Nevis	flag
                                🇰🇵	Flags	flag: North Korea	flag
                                🇰🇷	Flags	flag: South Korea	flag
                                🇰🇼	Flags	flag: Kuwait	flag
                                🇰🇾	Flags	flag: Cayman Islands	flag
                                🇰🇿	Flags	flag: Kazakhstan	flag
                                🇱🇦	Flags	flag: Laos	flag
                                🇱🇧	Flags	flag: Lebanon	flag
                                🇱🇨	Flags	flag: St. Lucia	flag
                                🇱🇮	Flags	flag: Liechtenstein	flag
                                🇱🇰	Flags	flag: Sri Lanka	flag
                                🇱🇷	Flags	flag: Liberia	flag
                                🇱🇸	Flags	flag: Lesotho	flag
                                🇱🇹	Flags	flag: Lithuania	flag
                                🇱🇺	Flags	flag: Luxembourg	flag
                                🇱🇻	Flags	flag: Latvia	flag
                                🇱🇾	Flags	flag: Libya	flag
                                🇲🇦	Flags	flag: Morocco	flag
                                🇲🇨	Flags	flag: Monaco	flag
                                🇲🇩	Flags	flag: Moldova	flag
                                🇲🇪	Flags	flag: Montenegro	flag
                                🇲🇫	Flags	flag: St. Martin	flag
                                🇲🇬	Flags	flag: Madagascar	flag
                                🇲🇭	Flags	flag: Marshall Islands	flag
                                🇲🇰	Flags	flag: North Macedonia	flag
                                🇲🇱	Flags	flag: Mali	flag
                                🇲🇲	Flags	flag: Myanmar (Burma)	flag
                                🇲🇳	Flags	flag: Mongolia	flag
                                🇲🇴	Flags	flag: Macao SAR China	flag
                                🇲🇵	Flags	flag: Northern Mariana Islands	flag
                                🇲🇶	Flags	flag: Martinique	flag
                                🇲🇷	Flags	flag: Mauritania	flag
                                🇲🇸	Flags	flag: Montserrat	flag
                                🇲🇹	Flags	flag: Malta	flag
                                🇲🇺	Flags	flag: Mauritius	flag
                                🇲🇻	Flags	flag: Maldives	flag
                                🇲🇼	Flags	flag: Malawi	flag
                                🇲🇽	Flags	flag: Mexico	flag
                                🇲🇾	Flags	flag: Malaysia	flag
                                🇲🇿	Flags	flag: Mozambique	flag
                                🇳🇦	Flags	flag: Namibia	flag
                                🇳🇨	Flags	flag: New Caledonia	flag
                                🇳🇪	Flags	flag: Niger	flag
                                🇳🇫	Flags	flag: Norfolk Island	flag
                                🇳🇬	Flags	flag: Nigeria	flag
                                🇳🇮	Flags	flag: Nicaragua	flag
                                🇳🇱	Flags	flag: Netherlands	flag
                                🇳🇴	Flags	flag: Norway	flag
                                🇳🇵	Flags	flag: Nepal	flag
                                🇳🇷	Flags	flag: Nauru	flag
                                🇳🇺	Flags	flag: Niue	flag
                                🇳🇿	Flags	flag: New Zealand	flag
                                🇴🇲	Flags	flag: Oman	flag
                                🇵🇦	Flags	flag: Panama	flag
                                🇵🇪	Flags	flag: Peru	flag
                                🇵🇫	Flags	flag: French Polynesia	flag
                                🇵🇬	Flags	flag: Papua New Guinea	flag
                                🇵🇭	Flags	flag: Philippines	flag
                                🇵🇰	Flags	flag: Pakistan	flag
                                🇵🇱	Flags	flag: Poland	flag
                                🇵🇲	Flags	flag: St. Pierre & Miquelon	flag
                                🇵🇳	Flags	flag: Pitcairn Islands	flag
                                🇵🇷	Flags	flag: Puerto Rico	flag
                                🇵🇸	Flags	flag: Palestinian Territories	flag
                                🇵🇹	Flags	flag: Portugal	flag
                                🇵🇼	Flags	flag: Palau	flag
                                🇵🇾	Flags	flag: Paraguay	flag
                                🇶🇦	Flags	flag: Qatar	flag
                                🇷🇪	Flags	flag: Réunion	flag
                                🇷🇴	Flags	flag: Romania	flag
                                🇷🇸	Flags	flag: Serbia	flag
                                🇷🇺	Flags	flag: Russia	flag
                                🇷🇼	Flags	flag: Rwanda	flag
                                🇸🇦	Flags	flag: Saudi Arabia	flag
                                🇸🇧	Flags	flag: Solomon Islands	flag
                                🇸🇨	Flags	flag: Seychelles	flag
                                🇸🇩	Flags	flag: Sudan	flag
                                🇸🇪	Flags	flag: Sweden	flag
                                🇸🇬	Flags	flag: Singapore	flag
                                🇸🇭	Flags	flag: St. Helena	flag
                                🇸🇮	Flags	flag: Slovenia	flag
                                🇸🇯	Flags	flag: Svalbard & Jan Mayen	flag
                                🇸🇰	Flags	flag: Slovakia	flag
                                🇸🇱	Flags	flag: Sierra Leone	flag
                                🇸🇲	Flags	flag: San Marino	flag
                                🇸🇳	Flags	flag: Senegal	flag
                                🇸🇴	Flags	flag: Somalia	flag
                                🇸🇷	Flags	flag: Suriname	flag
                                🇸🇸	Flags	flag: South Sudan	flag
                                🇸🇹	Flags	flag: São Tomé & Príncipe	flag
                                🇸🇻	Flags	flag: El Salvador	flag
                                🇸🇽	Flags	flag: Sint Maarten	flag
                                🇸🇾	Flags	flag: Syria	flag
                                🇸🇿	Flags	flag: Eswatini	flag
                                🇹🇦	Flags	flag: Tristan da Cunha	flag
                                🇹🇨	Flags	flag: Turks & Caicos Islands	flag
                                🇹🇩	Flags	flag: Chad	flag
                                🇹🇫	Flags	flag: French Southern Territories	flag
                                🇹🇬	Flags	flag: Togo	flag
                                🇹🇭	Flags	flag: Thailand	flag
                                🇹🇯	Flags	flag: Tajikistan	flag
                                🇹🇰	Flags	flag: Tokelau	flag
                                🇹🇱	Flags	flag: Timor-Leste	flag
                                🇹🇲	Flags	flag: Turkmenistan	flag
                                🇹🇳	Flags	flag: Tunisia	flag
                                🇹🇴	Flags	flag: Tonga	flag
                                🇹🇷	Flags	flag: Türkiye	flag
                                🇹🇹	Flags	flag: Trinidad & Tobago	flag
                                🇹🇻	Flags	flag: Tuvalu	flag
                                🇹🇼	Flags	flag: Taiwan	flag
                                🇹🇿	Flags	flag: Tanzania	flag
                                🇺🇦	Flags	flag: Ukraine	flag
                                🇺🇬	Flags	flag: Uganda	flag
                                🇺🇲	Flags	flag: U.S. Outlying Islands	flag
                                🇺🇳	Flags	flag: United Nations	flag
                                🇺🇸	Flags	flag: United States	flag
                                🇺🇾	Flags	flag: Uruguay	flag
                                🇺🇿	Flags	flag: Uzbekistan	flag
                                🇻🇦	Flags	flag: Vatican City	flag
                                🇻🇨	Flags	flag: St. Vincent & Grenadines	flag
                                🇻🇪	Flags	flag: Venezuela	flag
                                🇻🇬	Flags	flag: British Virgin Islands	flag
                                🇻🇮	Flags	flag: U.S. Virgin Islands	flag
                                🇻🇳	Flags	flag: Vietnam	flag
                                🇻🇺	Flags	flag: Vanuatu	flag
                                🇼🇫	Flags	flag: Wallis & Futuna	flag
                                🇼🇸	Flags	flag: Samoa	flag
                                🇽🇰	Flags	flag: Kosovo	flag
                                🇾🇪	Flags	flag: Yemen	flag
                                🇾🇹	Flags	flag: Mayotte	flag
                                🇿🇦	Flags	flag: South Africa	flag
                                🇿🇲	Flags	flag: Zambia	flag
                                🇿🇼	Flags	flag: Zimbabwe	flag
                                🏴󠁧󠁢󠁥󠁮󠁧󠁿	Flags	flag: England	flag
                                🏴󠁧󠁢󠁳󠁣󠁴󠁿	Flags	flag: Scotland	flag
                                🏴󠁧󠁢󠁷󠁬󠁳󠁿	Flags	flag: Wales	flag
                                """;
}
